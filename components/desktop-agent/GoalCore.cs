using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>A SPEC-1 goal-run failure with a stable machine-readable code. The
/// server boundary (GoalRuns) converts it to AgentError, the same pattern
/// LiveWatch uses for LiveError. Messages name the offending key only;
/// submitted values are never echoed.</summary>
internal sealed class GoalError : Exception
{
    public string Code { get; }
    public GoalError(string code, string message) : base(message) { Code = code; }
}

/// <summary>SPEC-1 recipes are a fixed server-side table: the caller names a
/// recipe, never the key or the timing. v1 ships exactly one recipe.</summary>
internal sealed record GoalRecipe(string Id, string Key, int KeyMs, string AnchorProcess);

internal static class GoalRecipes
{
    public static readonly GoalRecipe GymEnterV1 = new("gym-enter-v1", "E", 80, "reflex-gym");

    private static readonly Dictionary<string, GoalRecipe> Table = new()
    {
        [GymEnterV1.Id] = GymEnterV1,
    };

    public static GoalRecipe? Find(string id) => Table.TryGetValue(id, out var r) ? r : null;
}

/// <summary>The validated, defaulted goal-run request. Parsing is pure (no
/// desktop access) so it is unit-tested offline: unknown keys, wrong types and
/// out-of-range values are refused with BAD_ARGUMENT before any side effect.</summary>
internal sealed record GoalRunSpec(
    string InstanceId, string RunId, string Owner, long Hwnd, string RecipeId,
    string Trigger, string Success, string? StopDet,
    int DeadlineMs, int WithinMs, int SettleMs, int MaxInputs)
{
    internal const int DefaultDeadlineMs = 5000;
    internal const int DefaultWithinMs = 1500;
    internal const int DefaultSettleMs = 250;

    private static GoalError Bad(string message) => new("BAD_ARGUMENT", message);

    private static void OnlyKeys(JsonObject o, params string[] allowed)
    {
        foreach (var field in o)
            if (!allowed.Contains(field.Key))
                throw Bad($"unknown key '{field.Key}' in goal request");
    }

    private static string Str(JsonObject o, string key, bool required, int maxLen)
    {
        if (!o.TryGetPropertyValue(key, out var v))
            return required ? throw Bad($"goal request '{key}' is required") : null!;
        return v is JsonValue j && j.TryGetValue<string>(out var s) && s.Length > 0 && s.Length <= maxLen
            ? s : throw Bad($"goal request '{key}' must be a string of 1..{maxLen} chars");
    }

    private static int Int(JsonObject o, string key, int min, int max, bool required, int fallback = 0)
    {
        if (!o.TryGetPropertyValue(key, out var v))
            return required ? throw Bad($"goal request '{key}' is required") : fallback;
        return v is JsonValue j && j.TryGetValue<int>(out var n) && n >= min && n <= max
            ? n : throw Bad($"goal request '{key}' must be an integer {min}..{max}");
    }

    private static long Long(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var v))
            throw Bad($"goal request '{key}' is required");
        if (v is JsonValue j && j.TryGetValue<long>(out var n)) return n;
        if (v is JsonValue k && k.TryGetValue<int>(out var m)) return m;
        throw Bad($"goal request '{key}' must be an integer");
    }

    internal static bool IsRunId(string s)
    {
        if (s.Length is < 1 or > 64) return false;
        foreach (char c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        return true;
    }

    internal static bool IsDetId(string s)
    {
        if (s.Length is < 1 or > 40) return false;
        foreach (char c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        return true;
    }

    private static string DetId(JsonObject o, string key, bool required)
    {
        if (!o.TryGetPropertyValue(key, out var v))
            return required ? throw Bad($"goal request '{key}' is required") : null!;
        return v is JsonValue j && j.TryGetValue<string>(out var s) && IsDetId(s)
            ? s : throw Bad($"goal request '{key}' must be a detector id (1..40 chars: letters, digits, '_' or '-')");
    }

    public static GoalRunSpec ParseRun(JsonObject req)
    {
        OnlyKeys(req, "action", "instanceId", "runId", "owner", "hwnd", "recipe",
            "trigger", "success", "stopDet", "deadlineMs", "withinMs", "settleMs", "maxInputs");
        string instanceId = Str(req, "instanceId", true, 64);
        string runId = Str(req, "runId", true, 64);
        if (!IsRunId(runId)) throw Bad("goal request 'runId' must be 1..64 chars of letters, digits, '.', '_' or '-'");
        string owner = Str(req, "owner", true, 64);
        long hwnd = Long(req, "hwnd");
        if (hwnd <= 0) throw Bad("goal request 'hwnd' must be a positive window handle");
        string recipeId = Str(req, "recipe", true, 40);
        if (GoalRecipes.Find(recipeId) == null) throw Bad($"unknown recipe in goal request 'recipe'");
        string trigger = DetId(req, "trigger", true);
        string success = DetId(req, "success", true);
        string? stopDet = DetId(req, "stopDet", false);
        if (trigger == success) throw Bad("goal request 'trigger' and 'success' must be different detectors");
        if (stopDet != null && (stopDet == trigger || stopDet == success))
            throw Bad("goal request 'stopDet' must be a different detector from 'trigger' and 'success'");
        int deadlineMs = Int(req, "deadlineMs", 500, 15000, false, DefaultDeadlineMs);
        int withinMs = Int(req, "withinMs", 100, 5000, false, DefaultWithinMs);
        int settleMs = Int(req, "settleMs", 0, 1000, false, DefaultSettleMs);
        int maxInputs = Int(req, "maxInputs", 1, 1, true);
        return new GoalRunSpec(instanceId, runId, owner, hwnd, recipeId, trigger, success,
            stopDet, deadlineMs, withinMs, settleMs, maxInputs);
    }

    /// <summary>The defaulted request in a fixed key order: two requests are
    /// "the same run" iff their canonical forms are identical strings.</summary>
    public string Canonical() => new JsonObject
    {
        ["runId"] = RunId,
        ["owner"] = Owner,
        ["hwnd"] = Hwnd,
        ["recipe"] = RecipeId,
        ["trigger"] = Trigger,
        ["success"] = Success,
        ["stopDet"] = StopDet,
        ["deadlineMs"] = DeadlineMs,
        ["withinMs"] = WithinMs,
        ["settleMs"] = SettleMs,
        ["maxInputs"] = MaxInputs,
    }.ToJsonString();
}

/// <summary>The validated goal-status / goal-cancel query: explicit owner and
/// the boot's instanceId are always required.</summary>
internal sealed record GoalQuerySpec(string InstanceId, string Owner, string RunId)
{
    public static GoalQuerySpec Parse(JsonObject req)
    {
        foreach (var field in req)
            if (field.Key is not ("action" or "instanceId" or "owner" or "runId"))
                throw new GoalError("BAD_ARGUMENT", $"unknown key '{field.Key}' in goal query");
        string Str(string key)
        {
            if (!req.TryGetPropertyValue(key, out var v))
                throw new GoalError("BAD_ARGUMENT", $"goal query '{key}' is required");
            return v is JsonValue j && j.TryGetValue<string>(out var s) && s.Length > 0 && s.Length <= 64
                ? s : throw new GoalError("BAD_ARGUMENT", $"goal query '{key}' must be a string of 1..64 chars");
        }
        string instanceId = Str("instanceId"), owner = Str("owner"), runId = Str("runId");
        if (!GoalRunSpec.IsRunId(runId))
            throw new GoalError("BAD_ARGUMENT", "goal query 'runId' must be 1..64 chars of letters, digits, '.', '_' or '-'");
        return new GoalQuerySpec(instanceId, owner, runId);
    }
}

/// <summary>Monotonic clock for one run. Production uses a per-run Stopwatch;
/// tests inject a virtual clock so every state and boundary is deterministic.</summary>
internal interface IGoalClock
{
    long NowMs { get; }
}

internal sealed class SystemGoalClock : IGoalClock
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    public long NowMs => _sw.ElapsedMilliseconds;
}

internal sealed class VirtualGoalClock : IGoalClock
{
    public long NowMs { get; set; }
    public void Advance(long ms) => NowMs += ms;
}

/// <summary>A point-in-time snapshot of one detector, taken by the
/// environment. Version is an opaque token: it must change iff the detector's
/// definition (identity, threshold or calibration) changes.</summary>
internal sealed record DetSnap(bool Exists, string? Version, string State, bool HasThreshold, bool Fire)
{
    public static readonly DetSnap Missing = new(false, null, "missing", false, false);
    public bool ArmedOk => State == "armed";
    public bool Stale => State == "stale";
    public bool CalibratedOk => State is "calibrated" or "shadow" or "armed";
}

/// <summary>Environment-side validation of the three detectors, shared by the
/// production manager and the unit tests so the rules live in exactly one
/// place. Detector faults use the same codes watch-live uses.</summary>
internal static class GoalValidation
{
    public static void CheckDetectors(GoalRunSpec spec, DetSnap trigger, DetSnap success, DetSnap? stop)
    {
        if (!trigger.Exists) throw new GoalError("BAD_ARGUMENT", $"unknown trigger detector");
        if (!trigger.HasThreshold) throw new GoalError("DETECTOR_UNCALIBRATED", "trigger detector has no threshold");
        if (trigger.Stale) throw new GoalError("DETECTOR_STALE", "trigger detector is stale");
        if (!trigger.Fire) throw new GoalError("DETECTOR_NO_FIRE_RIGHTS", "trigger detector has no fire rights");
        if (!trigger.ArmedOk) throw new GoalError("DETECTOR_NOT_ARMED", "trigger detector is not armed");
        CheckSuccessLike(success, "success");
        if (stop != null) CheckSuccessLike(stop, "stopDet");
    }

    private static void CheckSuccessLike(DetSnap snap, string role)
    {
        if (!snap.Exists) throw new GoalError("BAD_ARGUMENT", $"unknown {role} detector");
        if (snap.Stale) throw new GoalError("DETECTOR_STALE", $"{role} detector is stale");
        if (!snap.HasThreshold || !snap.CalibratedOk)
            throw new GoalError("DETECTOR_UNCALIBRATED", $"{role} detector is not calibrated");
    }
}

/// <summary>One event from the shared event history, reduced to what a run
/// correlates on: the dedicated watch registrations are identified by their
/// watch id, never by detector alone (another owner's watch on the same
/// detector must not drive this run).</summary>
internal sealed record GoalEvent(long Seq, string Type, string WatchId);

internal sealed record GoalEventPage(IReadOnlyList<GoalEvent> Events, long Next, int Dropped);

internal enum SendPhase { Pending, Sent, Released, AbortedBeforeSend, AbortedAfterSend, ReleaseFailed }

/// <summary>The send channel's report. WatermarkSeq is the event-history
/// position observed at the moment the actual key-down was seen: only success
/// evidence at or after it can confirm the run.</summary>
internal sealed record SendStatus(SendPhase Phase, long SentAtMs, long WatermarkSeq, string? Reason)
{
    public static readonly SendStatus PendingStatus = new(SendPhase.Pending, -1, -1, null);
}

/// <summary>Everything a run needs from the outside world. The production
/// implementation (GoalRun.cs) drives WatchOps/PlanScheduler/ReflexEvents;
/// tests substitute a scripted fake. All methods must be cheap except
/// Observe (a fresh detector evaluation) and ReadEvents (may wait briefly).</summary>
internal interface IGoalEnv
{
    DetSnap Probe(string detId);
    /// <summary>A fresh observation of one detector, started at call time:
    /// true = over threshold, false = under, null = cannot observe now.</summary>
    bool? Observe(string detId);
    long EventNext { get; }
    GoalEventPage ReadEvents(long cursor);
    /// <summary>Starts the recipe's single key send (settle delay included).
    /// The pre-send guard re-checks run inside the send channel itself.</summary>
    void BeginSend();
    SendStatus PollSend();
    /// <summary>Cancels this run's unsent send parts and releases its held keys.</summary>
    void AbortSend();
    void UnregisterDedicated();
    void ReleaseSlot();
    /// <summary>Keys this run still holds (0 after a clean cleanup).</summary>
    int HeldKeyCount();
    void ReleaseAllKeys();
}

internal enum GoalState
{
    Checking, Armed, Settling, Sent, Verifying,
    Confirmed, AlreadySatisfied, Timeout, Aborted, Unconfirmed, CleanupFailed,
}

internal static class GoalStateNames
{
    public static string Of(GoalState s) => s switch
    {
        GoalState.Checking => "checking",
        GoalState.Armed => "armed",
        GoalState.Settling => "settling",
        GoalState.Sent => "sent",
        GoalState.Verifying => "verifying",
        GoalState.Confirmed => "confirmed",
        GoalState.AlreadySatisfied => "already-satisfied",
        GoalState.Timeout => "timeout",
        GoalState.Aborted => "aborted",
        GoalState.Unconfirmed => "unconfirmed",
        GoalState.CleanupFailed => "cleanup-failed",
        _ => "unknown",
    };

    public static bool IsTerminal(GoalState s) => s >= GoalState.Confirmed;
}

/// <summary>The goal-run state machine. One instance per run; driven by Tick()
/// from the run's own thread (never while holding the desktop gate). All
/// timing comes from the injected clock, all outside effects from the
/// injected environment, so the full state graph is unit-testable.</summary>
internal sealed class GoalRunMachine
{
    private readonly GoalRunSpec _spec;
    private readonly GoalRecipe _recipe;
    private readonly IGoalEnv _env;
    private readonly IGoalClock _clock;
    private readonly string _triggerWatchId, _successWatchId, _stopWatchId;
    private long _cursor;
    private readonly Dictionary<string, string> _pinned = new();
    private bool _sendBegun, _suppressSend, _successSeen;
    private long _watermarkSeq = -1;

    public GoalState State { get; private set; } = GoalState.Checking;
    public int Inputs { get; private set; }
    public long FireSeq { get; private set; } = -1;
    public long? OutcomeSeq { get; private set; }
    public string? Met { get; private set; }
    public string? Missing { get; private set; }
    public string? LastState { get; private set; }
    public string? Reason { get; private set; }
    public GoalState? Underlying { get; private set; }
    public long AcceptMs { get; }
    public long DeadlineAbs { get; }
    public long SentAtMs { get; private set; } = -1;
    public long TerminalAtMs { get; private set; } = -1;
    public volatile bool CancelRequested;
    public bool IsTerminal => GoalStateNames.IsTerminal(State);
    public long ElapsedMs => (IsTerminal ? TerminalAtMs : _clock.NowMs) - AcceptMs;

    public GoalRunMachine(GoalRunSpec spec, GoalRecipe recipe, IGoalEnv env, IGoalClock clock,
        string triggerWatchId, string successWatchId, string? stopWatchId, long eventCursor)
    {
        _spec = spec; _recipe = recipe; _env = env; _clock = clock;
        _triggerWatchId = triggerWatchId; _successWatchId = successWatchId;
        _stopWatchId = stopWatchId ?? "";
        _cursor = eventCursor;
        AcceptMs = clock.NowMs;
        DeadlineAbs = AcceptMs + spec.DeadlineMs;
    }

    /// <summary>Pins detector versions and takes the accept-time readings:
    /// a stop condition already true wins over everything; a success already
    /// true ends the run as already-satisfied with zero inputs.</summary>
    public void Start()
    {
        Pin(_spec.Trigger); Pin(_spec.Success);
        if (_spec.StopDet != null) Pin(_spec.StopDet);
        if (_spec.StopDet != null && _env.Observe(_spec.StopDet) == true)
        { Finish(GoalState.Aborted, "stop-condition"); return; }
        if (_env.Observe(_spec.Success) == true)
        { Finish(GoalState.AlreadySatisfied); return; }
        State = GoalState.Armed;
    }

    private void Pin(string detId)
    {
        var snap = _env.Probe(detId);
        _pinned[detId] = snap.Version ?? "";
    }

    private bool VersionsIntact()
    {
        foreach (var (detId, version) in _pinned)
        {
            var snap = _env.Probe(detId);
            if (!snap.Exists || snap.Version != version) return false;
        }
        return true;
    }

    public void Tick()
    {
        if (IsTerminal || State == GoalState.Checking) return;
        long now = _clock.NowMs;

        if (CancelRequested)
        {
            if (_sendBegun) _env.AbortSend();
            Finish(GoalState.Aborted, "cancelled");
            return;
        }
        if (!VersionsIntact())
        {
            if (_sendBegun) _env.AbortSend();
            Finish(GoalState.Aborted, "guard-lost");
            return;
        }

        // Send progress first: a dispatch observed in this tick re-frames how
        // the events drained below are interpreted.
        if (State is GoalState.Settling or GoalState.Sent) PollSendProgress();
        if (IsTerminal) return;

        var page = _env.ReadEvents(_cursor);
        _cursor = page.Next;
        if (page.Dropped > 0 && State is GoalState.Armed or GoalState.Settling)
        {
            if (_sendBegun) _env.AbortSend();
            Finish(GoalState.Aborted, "event-history-gap");
            return;
        }
        foreach (var ev in page.Events)
        {
            if (ev.Type != "fire") continue;
            if (_stopWatchId.Length > 0 && ev.WatchId == _stopWatchId)
            {
                if (_sendBegun) _env.AbortSend();
                Finish(GoalState.Aborted, "stop-condition");
                return;
            }
            if (ev.WatchId == _successWatchId)
            {
                if (State == GoalState.Armed) { Finish(GoalState.AlreadySatisfied); return; }
                if (State is GoalState.Sent or GoalState.Verifying &&
                    _watermarkSeq >= 0 && ev.Seq >= _watermarkSeq)
                { _successSeen = true; OutcomeSeq = ev.Seq; }
            }
            else if (ev.WatchId == _triggerWatchId)
            {
                if (State == GoalState.Armed && !_suppressSend) OnTriggerFire(ev.Seq, now);
            }
        }

        switch (State)
        {
            case GoalState.Armed:
                if (now >= DeadlineAbs) Finish(GoalState.Timeout);
                break;
            case GoalState.Settling:
                if (now >= DeadlineAbs) { _env.AbortSend(); Finish(GoalState.Timeout); }
                break;
            case GoalState.Verifying:
                // Stop is re-checked before success: stop and success becoming
                // true together never counts as success.
                if (_spec.StopDet != null && _env.Observe(_spec.StopDet) == true)
                { Finish(GoalState.Aborted, "stop-condition"); return; }
                if (!_successSeen && _env.Observe(_spec.Success) == true) _successSeen = true;
                if (_successSeen) { Finish(GoalState.Confirmed); return; }
                if (now > SentAtMs + _spec.WithinMs) Finish(GoalState.Unconfirmed);
                break;
        }
    }

    private void OnTriggerFire(long seq, long now)
    {
        FireSeq = seq;
        long remaining = DeadlineAbs - now;
        // The send must fit: settle + the key press itself + the whole
        // confirmation window have to end before the (never extended)
        // deadline, otherwise the press is not sent at all.
        if (remaining < _spec.SettleMs + _recipe.KeyMs + _spec.WithinMs)
        { _suppressSend = true; return; }
        _sendBegun = true;
        _env.BeginSend();
        State = GoalState.Settling;
    }

    private void PollSendProgress()
    {
        var st = _env.PollSend();
        switch (st.Phase)
        {
            case SendPhase.Sent:
                if (State == GoalState.Settling)
                {
                    Inputs = 1;
                    SentAtMs = st.SentAtMs;
                    _watermarkSeq = st.WatermarkSeq;
                    State = GoalState.Sent;
                }
                break;
            case SendPhase.Released:
                if (State == GoalState.Sent) State = GoalState.Verifying;
                else if (State == GoalState.Settling)
                {
                    // Dispatch and release both landed between two polls.
                    Inputs = 1;
                    SentAtMs = st.SentAtMs;
                    _watermarkSeq = st.WatermarkSeq;
                    State = GoalState.Verifying;
                }
                break;
            case SendPhase.AbortedBeforeSend:
                Finish(st.Reason switch
                {
                    "goal:success-already" => GoalState.AlreadySatisfied,
                    _ => GoalState.Aborted,
                }, st.Reason switch
                {
                    "goal:success-already" => null,
                    "goal:stop" => "stop-condition",
                    "goal:cancelled" => "cancelled",
                    var r => r,
                });
                break;
            case SendPhase.AbortedAfterSend:
                Inputs = 1;
                if (SentAtMs < 0) SentAtMs = st.SentAtMs;
                Finish(GoalState.Aborted, st.Reason == "goal:stop" ? "stop-condition" : st.Reason);
                break;
            case SendPhase.ReleaseFailed:
                Finish(GoalState.CleanupFailed, "key-release-failed");
                break;
        }
    }

    /// <summary>Terminal transition: own unsent send parts are cancelled, own
    /// held keys released and own registrations removed BEFORE the terminal
    /// state is published. A cleanup that cannot prove zero held keys turns
    /// the outcome into cleanup-failed, whatever the intended state was.</summary>
    private void Finish(GoalState terminal, string? reason = null)
    {
        LastState = GoalStateNames.Of(State);
        Reason = reason;
        Met = terminal is GoalState.Confirmed or GoalState.AlreadySatisfied ? _spec.Success : null;
        Missing = terminal switch
        {
            GoalState.Timeout => _spec.Trigger,
            GoalState.Unconfirmed => _spec.Success,
            _ => null,
        };
        if (terminal == GoalState.Unconfirmed) LastState = "sent";

        bool clean = Cleanup();
        TerminalAtMs = _clock.NowMs;
        if (!clean)
        {
            Underlying = terminal;
            State = GoalState.CleanupFailed;
            if (Reason == null) Reason = "cleanup-failed";
        }
        else State = terminal;
    }

    private bool Cleanup()
    {
        bool ok = true;
        try { _env.UnregisterDedicated(); } catch { ok = false; }
        try
        {
            if (_env.HeldKeyCount() > 0)
            {
                _env.ReleaseAllKeys();
                if (_env.HeldKeyCount() > 0) ok = false;
            }
        }
        catch { ok = false; }
        try { _env.ReleaseSlot(); } catch { ok = false; }
        return ok;
    }
}

/// <summary>One stored run: its defaulted request, its machine (once
/// created) and its completion signal. Records live for the boot only.</summary>
internal sealed class GoalRunRecord
{
    public required string Owner { get; init; }
    public required string RunId { get; init; }
    public required string Canonical { get; init; }
    public required GoalRunSpec Spec { get; init; }
    public GoalRunMachine? Machine { get; set; }
    public bool TerminalRecorded { get; set; }
    public readonly ManualResetEventSlim Done = new(false);
}

/// <summary>The per-boot run table: one record per (owner, runId), the last
/// 256 terminal results kept, evicted ids tombstoned up to 4096 so a late
/// query answers GOAL_EXPIRED instead of GOAL_NOT_FOUND. Admission (including
/// the factory that builds the machine) is serialized on the table lock, so
/// any number of identical resends attach to exactly one execution.</summary>
internal sealed class GoalTable
{
    public const int MaxResults = 256;
    public const int MaxTombstones = 4096;

    private readonly object _gate = new();
    private readonly Dictionary<(string, string), GoalRunRecord> _records = new();
    private readonly Queue<(string, string)> _completionOrder = new();
    private readonly HashSet<(string, string)> _tombstones = new();
    private readonly Queue<(string, string)> _tombstoneOrder = new();
    private int _terminalCount;

    public string InstanceId { get; }

    public GoalTable(string instanceId) { InstanceId = instanceId; }

    public void CheckInstance(string instanceId)
    {
        if (instanceId != InstanceId)
            throw new GoalError("GOAL_INSTANCE_CHANGED", "the instanceId belongs to a different server boot");
    }

    /// <summary>Returns (record, created). An identical resend attaches to
    /// the existing record, running or terminal; different content under the
    /// same id is GOAL_ID_CONFLICT; a fresh id at capacity is GOAL_CAPACITY.
    /// The factory runs under the lock and must be fast and non-blocking.</summary>
    public (GoalRunRecord Record, bool Created) Admit(GoalRunSpec spec, Func<GoalRunRecord> factory)
    {
        lock (_gate)
        {
            var key = (spec.Owner, spec.RunId);
            if (_records.TryGetValue(key, out var existing))
            {
                if (existing.Canonical != spec.Canonical())
                    throw new GoalError("GOAL_ID_CONFLICT", "runId was already used with a different request");
                return (existing, false);
            }
            // Results are capped at the most recent MaxResults: admitting a
            // new run evicts the oldest result into the tombstones. Only when
            // the tombstone store itself is full is a new run refused.
            if (_terminalCount >= MaxResults && !EvictOldest())
                throw new GoalError("GOAL_CAPACITY", "the run-result table is full for this boot");
            if (_tombstones.Remove(key)) _tombstoneOrderDequeue(key);
            var record = factory();
            _records[key] = record;
            return (record, true);
        }
    }

    private void _tombstoneOrderDequeue((string, string) key)
    {
        // Rare path (an evicted id is re-run): rebuild the order queue without it.
        var kept = _tombstoneOrder.Where(k => k != key).ToList();
        _tombstoneOrder.Clear();
        foreach (var k in kept) _tombstoneOrder.Enqueue(k);
    }

    public GoalRunRecord Lookup(string owner, string runId)
    {
        lock (_gate)
        {
            var key = (owner, runId);
            if (_records.TryGetValue(key, out var record)) return record;
            if (_tombstones.Contains(key))
                throw new GoalError("GOAL_EXPIRED", "the run result has been evicted for this boot");
            throw new GoalError("GOAL_NOT_FOUND", "no such run for this owner in this boot");
        }
    }

    /// <summary>Evicts the oldest terminal result into the tombstone set.
    /// Caller holds the lock. Returns false when the tombstone store is
    /// full: the result then stays put and new runs are refused instead of
    /// silently forgetting that the id ever existed.</summary>
    private bool EvictOldest()
    {
        while (_completionOrder.Count > 0)
        {
            var key = _completionOrder.Dequeue();
            if (!_records.TryGetValue(key, out var old) || !old.TerminalRecorded) continue;
            if (_tombstones.Count >= MaxTombstones) return false;
            _records.Remove(key);
            _terminalCount--;
            _tombstones.Add(key);
            _tombstoneOrder.Enqueue(key);
            return true;
        }
        return false;
    }

    /// <summary>Marks a record terminal exactly once, evicting the oldest
    /// results beyond MaxResults into the tombstone set.</summary>
    public void Complete(GoalRunRecord record)
    {
        lock (_gate)
        {
            if (record.TerminalRecorded) return;
            record.TerminalRecorded = true;
            _terminalCount++;
            _completionOrder.Enqueue((record.Owner, record.RunId));
            while (_terminalCount > MaxResults)
                if (!EvictOldest()) break;
        }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _records.Values.Count(r => r.Machine is { IsTerminal: false }); }
    }
}
