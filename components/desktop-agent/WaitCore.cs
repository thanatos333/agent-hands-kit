using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>SPEC-3 waitPolicy=signal: pure policy parsing, condition-source
/// classification and the wait planner. No desktop access in this file: the
/// server (Server.cs) supplies evaluations and OS notifications, this file
/// decides when the next evaluation is due and what the statistics mean.
/// The 150 ms periodic re-check is always kept as a safety net: notifications
/// are hints that wake an evaluation early, never evidence by themselves.</summary>
internal static class WaitCore
{
    internal const string FeatureId = "wait.signal.v1";
    internal const int FallbackMs = 150;
    internal const int MinSignalGapMs = 5;
    internal const int MaxConcurrentWaits = 4;
    internal const int MaxStableMs = 5000;

    /// <summary>Parse a waitPolicy object. Returns (policy, error); policy is
    /// null when the node is absent (caller keeps the legacy poll path).
    /// Unknown keys, wrong types and out-of-range values are errors so the
    /// caller can refuse with BAD_ARGUMENT before any side effect.</summary>
    internal static (WaitPolicy? policy, string? error) ParsePolicy(JsonNode? node, int timeoutMs)
    {
        if (node == null) return (null, null);
        if (node is not JsonObject o) return (null, "waitPolicy must be an object");
        foreach (var kv in o)
            if (kv.Key is not ("mode" or "stableMs"))
                return (null, $"unknown key '{kv.Key}' in waitPolicy");
        if (o["mode"] is not JsonValue mv || !mv.TryGetValue<string>(out var mode))
            return (null, "waitPolicy.mode is required and must be a string");
        if (mode != "signal") return (null, $"waitPolicy.mode must be \"signal\" (got '{mode}')");
        int stableMs = 0;
        if (o["stableMs"] != null)
        {
            if (o["stableMs"] is not JsonValue sv || !sv.TryGetValue<int>(out stableMs))
                return (null, "waitPolicy.stableMs must be an integer");
            if (stableMs < 0 || stableMs > MaxStableMs)
                return (null, $"waitPolicy.stableMs must be 0..{MaxStableMs}");
        }
        if (stableMs > timeoutMs)
            return (null, $"waitPolicy.stableMs ({stableMs}) exceeds the wait timeout ({timeoutMs})");
        return (new WaitPolicy(stableMs), null);
    }

    /// <summary>Validate an explicitly supplied timeout for a signal wait:
    /// it must be a JSON integer in 100..60000 (no silent clamping).</summary>
    internal static string? ValidateTimeout(JsonNode? node, string key)
    {
        if (node == null) return null;
        if (node is not JsonValue v || !v.TryGetValue<int>(out int ms))
            return $"{key} must be an integer";
        return ms is < 100 or > 60000 ? $"{key} must be 100..60000" : null;
    }

    /// <summary>Which notification sources a condition can wake on, found by
    /// recursive scan. "not" contributes its inner sources. Anything else
    /// (pixel, regionDominant, text/OCR, ...) stays on the periodic check.</summary>
    internal static WaitSource Classify(JsonObject cond)
    {
        var src = WaitSource.Poll;
        void Scan(JsonObject o)
        {
            foreach (var kv in o)
            {
                switch (kv.Key)
                {
                    case "window": case "windowExists": case "windowGone": case "process":
                        src |= WaitSource.Window; break;
                    case "uiaText":
                        src |= WaitSource.Uia; break;
                    case "not":
                        if (kv.Value is JsonObject inner) Scan(inner);
                        break;
                }
            }
        }
        Scan(cond);
        return src;
    }

    internal static string SourceName(WaitSource src) => src switch
    {
        WaitSource.Window => "window",
        WaitSource.Uia => "uia",
        WaitSource.Window | WaitSource.Uia => "mixed",
        _ => "poll",
    };
}

internal sealed record WaitPolicy(int StableMs);

[Flags]
internal enum WaitSource { Poll = 0, Window = 1, Uia = 2 }

/// <summary>Concurrent-wait subscription budget (SPEC-3: at most 4 signal
/// waits at once; beyond that the caller falls back to polling). Acquire
/// returns null when the budget is exhausted. Dispose releases exactly once.</summary>
internal static class WaitSlots
{
    private static int active;
    internal static int Active => Volatile.Read(ref active);

    internal static IDisposable? TryAcquire()
    {
        while (true)
        {
            int cur = Volatile.Read(ref active);
            if (cur >= WaitCore.MaxConcurrentWaits) return null;
            if (Interlocked.CompareExchange(ref active, cur + 1, cur) == cur) return new Lease();
        }
    }

    private sealed class Lease : IDisposable
    {
        private int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) Interlocked.Decrement(ref active);
        }
    }
}

/// <summary>One signal wait's bookkeeping: generation, deadline, first-true
/// observation, pending notification bit, next periodic check and statistics.
/// All times are caller-supplied monotonic milliseconds so the planner is
/// unit-testable on a virtual clock. A true observed after the deadline is
/// never adopted; a single false observation resets the stability clock.</summary>
internal sealed class WaitContext
{
    private static long generations;
    internal long Generation { get; } = Interlocked.Increment(ref generations);
    internal long StartMs { get; }
    internal int TimeoutMs { get; }
    internal int StableMs { get; }
    internal long DeadlineMs => StartMs + TimeoutMs;

    internal int Signals { get; private set; }
    internal int Checks { get; private set; }
    internal int FallbackChecks { get; private set; }
    internal long? FirstTrueMs { get; private set; }
    internal bool LastMet { get; private set; }
    internal bool SignalPending { get; private set; }
    internal long NextPeriodicMs => lastCheckMs + WaitCore.FallbackMs;
    private long lastCheckMs;
    private long lastSignalCheckMs = long.MinValue / 2;
    private bool disposed;
    internal bool Disposed => disposed;
    internal void MarkDisposed() => disposed = true;

    internal WaitContext(long startMs, int timeoutMs, int stableMs)
    {
        StartMs = startMs; TimeoutMs = timeoutMs; StableMs = stableMs;
        lastCheckMs = startMs;
    }

    /// <summary>Notification callback side: count it and set the wake bit.
    /// Stale generations and post-dispose callbacks are ignored.</summary>
    internal void OnSignal(long generation)
    {
        if (disposed || generation != Generation) return;
        Signals++;
        SignalPending = true;
    }

    /// <summary>Record one real evaluation. fallback=true when the periodic
    /// 150 ms re-check (not a signal, not the initial or stability check)
    /// triggered it. Returns true when the wait is satisfied: met, the
    /// stability window has elapsed, and the satisfying observation is not
    /// past the deadline.</summary>
    internal bool RecordCheck(long nowMs, bool met, bool fallback)
    {
        Checks++;
        if (fallback) FallbackChecks++;
        if (SignalPending) { SignalPending = false; lastSignalCheckMs = nowMs; }
        lastCheckMs = nowMs;
        LastMet = met;
        if (!met) { FirstTrueMs = null; return false; }
        FirstTrueMs ??= nowMs;
        if (nowMs > DeadlineMs) return false; // never adopt a post-deadline true
        return nowMs - FirstTrueMs.Value >= StableMs;
    }

    /// <summary>Earliest next wake time: a pending signal (throttled to one
    /// signal-driven check per MinSignalGapMs), the periodic re-check 150 ms
    /// after the last check (never postponed by signal bursts), the stability
    /// deadline while a true is ageing, or the overall deadline.</summary>
    internal long NextWakeMs(long nowMs)
    {
        long next = DeadlineMs;
        long periodic = lastCheckMs + WaitCore.FallbackMs;
        if (periodic < next) next = periodic;
        if (LastMet && FirstTrueMs is long ft)
        {
            long stableAt = ft + StableMs;
            if (stableAt > nowMs && stableAt < next) next = stableAt;
        }
        if (SignalPending)
        {
            long at = Math.Max(nowMs, lastSignalCheckMs + WaitCore.MinSignalGapMs);
            if (at < next) next = at;
        }
        return next;
    }

    internal JsonObject Stats(string source) => new()
    {
        ["source"] = source,
        ["signals"] = Signals,
        ["checks"] = Checks,
        ["fallbackChecks"] = FallbackChecks,
        ["stableMs"] = StableMs,
    };
}
