using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Learning-and-adjustment v1 (CEREBELLUM-LEARN §6): the pure
/// logic of verify re-observation strategies. A standalone `verify`
/// whose first evaluation does not pass re-checks until its deadline;
/// HOW it waits between walks is the strategy:
///
///   current — the standing behaviour: a fixed 250 ms sleep.
///   fixed   — a fixed short sleep, one of the declared candidate
///             intervals (80 / 150 / 250 ms).
///   signal  — sleep on the window's UIA notifications (SnapshotSignal)
///             with a periodic re-check at the candidate interval as
///             the fallback for changes that raise no notification.
///   history — signal wake, with the fallback interval CHOSEN from the
///             journal: the median elapsed time of past passing verify
///             calls (same environment class) mapped onto the same
///             candidate set. No samples -> the middle candidate.
///
/// The strategy is per-request and opt-in ("reobs" in the verify
/// request); an absent "reobs" is exactly "current". Two exclusions
/// are enforced in VerifyCore.Parse: transaction-internal verifies
/// never see a strategy (TransactionOps calls VerifyPinned, which
/// strips the key), and a persisted check that may Invoke a reload is
/// refused a non-default strategy — re-observation timing must never
/// leak into the safety machinery or into a check that can act.
/// All judgement here is offline and unit-tested; VerifyOps owns the
/// UIA walking and the actual sleeping.</summary>
internal static class ReobsCore
{
    public static readonly string[] Strategies = { "current", "fixed", "signal", "history" };
    public static readonly int[] CandidateIntervals = { 80, 150, 250 };
    public const int CurrentIntervalMs = 250;
    public const int DefaultFallbackMs = 150;

    /// <summary>Parse and validate the optional "reobs" object of a
    /// verify request. Absent -> ("current", 250, present: false).
    /// intervalMs, when present, must be one of the candidates; "fixed"
    /// requires it (the caller is choosing the period, so it must say
    /// which); "signal"/"history" treat it as the periodic fallback
    /// (default 150); "current" accepts only an absent interval or 250
    /// (anything else would silently change the standing behaviour).</summary>
    public static (string Strategy, int IntervalMs, bool Present, string? Error) Parse(JsonObject req)
    {
        if (req["reobs"] == null) return ("current", CurrentIntervalMs, false, null);
        if (req["reobs"] is not JsonObject o) return ("current", CurrentIntervalMs, true, "reobs must be an object");
        foreach (var kv in o)
            if (kv.Key is not ("strategy" or "intervalMs"))
                return ("current", CurrentIntervalMs, true, $"unknown key '{kv.Key}' in reobs");
        if (o["strategy"] is not JsonValue sv || !sv.TryGetValue<string>(out var strategy) || strategy.Length == 0)
            return ("current", CurrentIntervalMs, true, "reobs needs a 'strategy' string");
        if (!Strategies.Contains(strategy))
            return ("current", CurrentIntervalMs, true, $"reobs.strategy must be one of {string.Join("/", Strategies)}");
        int? interval = null;
        if (o["intervalMs"] != null)
        {
            if (o["intervalMs"] is not JsonValue iv || !iv.TryGetValue<int>(out var ms))
                return (strategy, CurrentIntervalMs, true, "reobs.intervalMs must be an integer");
            if (!CandidateIntervals.Contains(ms))
                return (strategy, CurrentIntervalMs, true, $"reobs.intervalMs must be one of {string.Join("/", CandidateIntervals)}");
            interval = ms;
        }
        return strategy switch
        {
            "current" => interval is null or CurrentIntervalMs
                ? ("current", CurrentIntervalMs, true, null)
                : ("current", CurrentIntervalMs, true, "reobs.strategy 'current' always uses 250 ms; omit intervalMs"),
            "fixed" => interval != null
                ? ("fixed", interval.Value, true, null)
                : ("fixed", CurrentIntervalMs, true, "reobs.strategy 'fixed' needs intervalMs (80/150/250)"),
            _ => (strategy, interval ?? DefaultFallbackMs, true, null), // signal / history
        };
    }

    /// <summary>The history strategy's only learning rule, v1: take the
    /// median elapsed time of past PASSING verify calls (the calls that
    /// needed re-observation and eventually passed are the informative
    /// ones; the caller pre-filters), and pick the coarsest candidate
    /// that still polls several times inside that window. Fast-settling
    /// environments earn the 80 ms poll; slow ones stop paying for
    /// walks that cannot succeed yet and poll at 250 ms. No samples ->
    /// the middle candidate (no evidence, no extremity).</summary>
    public static int PickInterval(IReadOnlyList<long> passElapsedMs)
    {
        if (passElapsedMs.Count == 0) return DefaultFallbackMs;
        var sorted = passElapsedMs.OrderBy(x => x).ToList();
        long median = sorted[sorted.Count / 2];
        return median <= 350 ? 80 : median <= 800 ? 150 : 250;
    }
}
