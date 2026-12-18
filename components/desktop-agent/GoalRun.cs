using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>SPEC-1 production adapter: everything GoalRunMachine needs from
/// the real desktop. Detector reads go through WatchOps, the single key send
/// goes through the shared PlanScheduler (so the actual dispatch is the same
/// LastWatchDispatch evidence watch plans produce), and the dedicated
/// registrations are ordinary Watch objects owned by this run — non-acting
/// (empty Then, no ReleaseHeld), so they publish fire events and nothing
/// else. The send's pre-press guard re-checks stop/success with fresh
/// observations inside the scheduler's blocked callback, and a scheduler
/// monitor keeps the guards live during the settle and the key hold.</summary>
internal sealed class GoalEnv : IGoalEnv
{
    private readonly GoalRunSpec _spec;
    private readonly GoalRecipe _recipe;
    private readonly IGoalClock _clock;
    private readonly Dictionary<string, string> _pinned = new();
    private WatchOps.Watch? _triggerWatch, _successWatch, _stopWatch;
    private Action _releaseSlot = () => { };
    private Func<bool> _cancelRequested = () => false;
    private long _gen = -1;
    private string _origin = "";
    private long _planCursor;
    private bool _dispatchSeen;
    private long _sentAtMs = -1, _watermarkSeq = -1;
    private SendStatus? _latched;
    private long _nextMonitorCheck;

    public string TriggerWatchId { get; }
    public string SuccessWatchId { get; }
    public string? StopWatchId { get; }

    public GoalEnv(GoalRunSpec spec, GoalRecipe recipe, IGoalClock clock)
    {
        _spec = spec; _recipe = recipe; _clock = clock;
        TriggerWatchId = $"goal:{spec.RunId}:t";
        SuccessWatchId = $"goal:{spec.RunId}:s";
        StopWatchId = spec.StopDet != null ? $"goal:{spec.RunId}:x" : null;
        _origin = "goal:" + spec.RunId;
    }

    public void Attach(Action releaseSlot, Func<bool> cancelRequested)
    {
        _releaseSlot = releaseSlot;
        _cancelRequested = cancelRequested;
    }

    // ------------------------------------------------------------ validation
    /// <summary>Accept-time environment validation: live target window in the
    /// recipe's process, the shared detector rules, and every detector
    /// anchored to exactly the target window. Throws GoalError.</summary>
    public void ValidateTargetAndDetectors()
    {
        if (!NativeMethods.IsWindowAlive((nint)_spec.Hwnd))
            throw new GoalError("BAD_ARGUMENT", "goal target window is not a live window");
        if (NativeMethods.GetWindowThreadProcessId((nint)_spec.Hwnd, out uint pid) == 0 || pid == 0)
            throw new GoalError("BAD_ARGUMENT", "goal target window has no process");
        string process;
        try { using var p = Process.GetProcessById((int)pid); process = p.ProcessName; }
        catch { throw new GoalError("BAD_ARGUMENT", "goal target process is not readable"); }
        if (!string.Equals(process, _recipe.AnchorProcess, StringComparison.OrdinalIgnoreCase))
            throw new GoalError("BAD_ARGUMENT", $"goal recipe '{_recipe.Id}' requires a '{_recipe.AnchorProcess}' window");

        var trigger = FullSnap(_spec.Trigger);
        var success = FullSnap(_spec.Success);
        var stop = _spec.StopDet != null ? FullSnap(_spec.StopDet) : null;
        GoalValidation.CheckDetectors(_spec, trigger, success, stop);
        foreach (var detId in DetIds())
        {
            var det = WatchOps.GoalDetector(detId);
            if (det?.Anchor == null)
                throw new GoalError("BAD_ARGUMENT", $"goal detector '{detId}' must be anchored to the target window");
            var resolved = Anchor.Resolve(det.Anchor);
            if (resolved == null || resolved.Hwnd != _spec.Hwnd)
                throw new GoalError("BAD_ARGUMENT", $"goal detector '{detId}' anchor does not resolve to the target window");
        }
    }

    private IEnumerable<string> DetIds()
    {
        yield return _spec.Trigger;
        yield return _spec.Success;
        if (_spec.StopDet != null) yield return _spec.StopDet;
    }

    private static string VersionToken(WatchOps.Detector det) =>
        $"{RuntimeHelpers.GetHashCode(det)}:{det.Threshold?.ToString("R", CultureInfo.InvariantCulture)}:" +
        $"{det.Calibration?["at"]?.ToJsonString() ?? ""}:{det.Removed}";

    private DetSnap FullSnap(string detId)
    {
        var det = WatchOps.GoalDetector(detId);
        if (det == null) return DetSnap.Missing;
        var state = WatchOps.GoalDetectorState(det);
        return new DetSnap(true, VersionToken(det), state.State, det.Threshold.HasValue, det.Fire);
    }

    // ------------------------------------------------------------ IGoalEnv
    public DetSnap Probe(string detId)
    {
        try
        {
            var det = WatchOps.GoalDetector(detId);
            if (det == null || det.Removed) return DetSnap.Missing;
            string state = det.Threshold == null ? "draft" : det.Schema == 1 || det.Armed ? "armed" : "calibrated";
            return new DetSnap(true, VersionToken(det), state, det.Threshold.HasValue, det.Fire);
        }
        catch { return DetSnap.Missing; }
    }

    public bool? Observe(string detId)
    {
        try { return WatchOps.GoalObserve(detId); }
        catch { return null; }
    }

    public long EventNext => WatchOps.NextSeq;

    public GoalEventPage ReadEvents(long cursor)
    {
        try
        {
            var page = WatchOps.EventLog.Read(new JsonObject { ["since"] = cursor, ["waitMs"] = 25 }, false);
            var events = new List<GoalEvent>();
            if (page["events"] is JsonArray arr)
                foreach (var node in arr)
                    if (node is JsonObject ev)
                        events.Add(new GoalEvent(
                            ev["seq"]?.GetValue<long>() ?? -1,
                            ev["type"]?.GetValue<string>() ?? "",
                            ev["id"]?.GetValue<string>() ?? ""));
            return new GoalEventPage(events,
                page["next"]?.GetValue<long>() ?? cursor,
                (int)(page["dropped"]?.GetValue<long>() ?? 0));
        }
        catch { return new GoalEventPage(Array.Empty<GoalEvent>(), cursor, 0); }
    }

    /// <summary>Registers the three dedicated watches and pins the detector
    /// versions the send guards compare against. Called before the machine
    /// starts; the event cursor was secured by the manager before this.</summary>
    public void RegisterDedicated()
    {
        foreach (var detId in DetIds()) _pinned[detId] = Probe(detId).Version ?? "";
        _triggerWatch = MakeWatch(TriggerWatchId, _spec.Trigger);
        _successWatch = MakeWatch(SuccessWatchId, _spec.Success);
        _stopWatch = _spec.StopDet != null ? MakeWatch(StopWatchId!, _spec.StopDet) : null;
        WatchOps.RegisterGoalWatch(_triggerWatch);
        WatchOps.RegisterGoalWatch(_successWatch);
        if (_stopWatch != null) WatchOps.RegisterGoalWatch(_stopWatch);
    }

    private WatchOps.Watch MakeWatch(string id, string detId) => new()
    {
        Id = id,
        Det = detId,
        Owner = _spec.Owner,
        Then = new List<WatchOps.Step>(),
        Once = false,
        ReleaseHeld = false,
        Shadow = false,
        AllowCalibrated = false,
        RefireMs = 50,
        SettleMs = 0,
        Expires = DateTime.Now.AddMilliseconds(_spec.DeadlineMs + 10000),
        RequireHwnd = _spec.Hwnd,
        Edge = true,
        SaveFrames = false,
    };

    public void UnregisterDedicated()
    {
        if (_triggerWatch != null) WatchOps.UnregisterGoalWatch(_triggerWatch);
        if (_successWatch != null) WatchOps.UnregisterGoalWatch(_successWatch);
        if (_stopWatch != null) WatchOps.UnregisterGoalWatch(_stopWatch);
    }

    private bool VersionsOk()
    {
        foreach (var (detId, version) in _pinned)
        {
            var snap = Probe(detId);
            if (!snap.Exists || snap.Version != version) return false;
        }
        return true;
    }

    // ------------------------------------------------------------ the send
    public void BeginSend()
    {
        _planCursor = WatchOps.NextSeq;
        var steps = new List<WatchOps.Step> { new(_recipe.Key, _recipe.KeyMs, 0) };
        _gen = WatchOps.StartGoalPlan(steps, _spec.SettleMs, _spec.Hwnd, _origin, _spec.Owner,
            BlockedAtSend, MonitorGuard);
    }

    /// <summary>Checked by the scheduler under its lock at the press instant:
    /// the authoritative pre-send re-check the spec requires.</summary>
    private string? BlockedAtSend()
    {
        if (_cancelRequested()) return "goal:cancelled";
        if (!VersionsOk()) return "goal:guard-lost";
        if (_spec.StopDet != null && Observe(_spec.StopDet) == true) return "goal:stop";
        if (Observe(_spec.Success) == true) return "goal:success-already";
        return null;
    }

    /// <summary>Polled by the scheduler while the plan is pending or holding.
    /// Cheap checks every call; fresh observations at most every 25 ms, and
    /// the success check stops applying once the press has actually gone
    /// out (from then on success is what the run is waiting for).</summary>
    private string? MonitorGuard()
    {
        if (_cancelRequested()) return "goal:cancelled";
        UpdateDispatch();
        long now = _clock.NowMs;
        if (now < _nextMonitorCheck) return null;
        _nextMonitorCheck = now + 25;
        if (!VersionsOk()) return "goal:guard-lost";
        if (_spec.StopDet != null && Observe(_spec.StopDet) == true) return "goal:stop";
        if (!_dispatchSeen && Observe(_spec.Success) == true) return "goal:success-already";
        return null;
    }

    private void UpdateDispatch()
    {
        if (_dispatchSeen || _gen < 0) return;
        var dispatch = WatchOps.GoalLastDispatch();
        if (dispatch is { } d && d.Generation == _gen && d.Origin == _origin)
        {
            _dispatchSeen = true;
            _sentAtMs = _clock.NowMs;
            _watermarkSeq = WatchOps.NextSeq;
        }
    }

    public SendStatus PollSend()
    {
        if (_latched != null) return _latched;
        if (_gen < 0) return SendStatus.PendingStatus;
        try
        {
            var page = WatchOps.EventLog.Read(new JsonObject { ["since"] = _planCursor }, false);
            if (page["next"] != null) _planCursor = page["next"]!.GetValue<long>();
            if (page["events"] is JsonArray arr)
                foreach (var node in arr)
                {
                    if (node is not JsonObject ev) continue;
                    string type = ev["type"]?.GetValue<string>() ?? "";
                    if (type is not ("plan-aborted" or "plan-superseded")) continue;
                    if (ev["gen"]?.GetValue<long>() != _gen) continue;
                    if (ev["origin"]?.GetValue<string>() != _origin) continue;
                    string reason = ev["reason"]?.GetValue<string>() ?? "superseded";
                    UpdateDispatch();
                    _latched = new SendStatus(
                        _dispatchSeen ? SendPhase.AbortedAfterSend : SendPhase.AbortedBeforeSend,
                        _sentAtMs, _watermarkSeq, reason);
                    return _latched;
                }
        }
        catch { }
        UpdateDispatch();
        if (!_dispatchSeen) return SendStatus.PendingStatus;
        var held = WatchOps.GoalHeldKeys();
        if (!held.Contains(_recipe.Key, StringComparer.OrdinalIgnoreCase))
        {
            _latched = new SendStatus(SendPhase.Released, _sentAtMs, _watermarkSeq, null);
            return _latched;
        }
        if (_clock.NowMs > _sentAtMs + _recipe.KeyMs + 750)
        {
            _latched = new SendStatus(SendPhase.ReleaseFailed, _sentAtMs, _watermarkSeq, null);
            return _latched;
        }
        return SendStatus.PendingStatus;
    }

    public void AbortSend()
    {
        if (_gen < 0 || _latched is { Phase: SendPhase.Released }) return;
        try { WatchOps.GoalCancelPlan(_origin + ":cleanup"); } catch { }
    }

    public int HeldKeyCount()
    {
        try { return WatchOps.GoalHeldKeys().Length; }
        catch { return 0; }
    }

    public void ReleaseAllKeys()
    {
        try { WatchOps.GoalReleasePlanKeys(); } catch { }
    }

    public void ReleaseSlot() => _releaseSlot();
}

/// <summary>SPEC-1 registry and request handlers: the shared run table
/// (GoalCore), the single execution slot (shared with SPEC-2's reservation
/// canon: no live session, no acting watch, no running plan, no busy plan
/// window, no in-flight desktop operation), and one runner thread per run.
/// The runner never holds the desktop gate while waiting.</summary>
internal static class GoalRuns
{
    internal const string FeatureId = "goal.once.v1";

    private static readonly GoalTable Table = new(NewInstanceId());
    internal static string InstanceId => Table.InstanceId;

    private static readonly object SlotGate = new();
    private static GoalRunRecord? _activeRecord;
    private static GoalEnv? _activeEnv;
    private static bool _slotTaken;

    private static string NewInstanceId() =>
        "boot-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    internal static bool AnyActive
    {
        get { lock (SlotGate) return _slotTaken; }
    }

    /// <summary>release-all priority: the active run (if any) is asked to
    /// abort; its own cleanup then releases its keys and registrations.</summary>
    internal static void RequestAbortAll(string reason)
    {
        GoalRunRecord? record;
        lock (SlotGate) record = _activeRecord;
        if (record?.Machine != null) record.Machine.CancelRequested = true;
    }

    internal static JsonNode StatusJson()
    {
        lock (SlotGate)
        {
            if (!_slotTaken || _activeRecord?.Machine == null)
                return new JsonObject { ["active"] = false };
            var m = _activeRecord.Machine;
            return new JsonObject
            {
                ["active"] = true,
                ["runId"] = _activeRecord.RunId,
                ["owner"] = _activeRecord.Owner,
                ["state"] = GoalStateNames.Of(m.State),
                ["inputs"] = m.Inputs,
            };
        }
    }

    internal static JsonNode Handle(string action, JsonObject req) => action switch
    {
        "goal-run" => HandleRun(req),
        "goal-status" => HandleQuery(req, cancel: false),
        "goal-cancel" => HandleQuery(req, cancel: true),
        _ => throw new AgentError("BAD_ARGUMENT", $"unknown goal action '{action}'"),
    };

    private static JsonNode HandleRun(JsonObject req)
    {
        GoalRunSpec spec;
        try { spec = GoalRunSpec.ParseRun(req); }
        catch (GoalError e) { throw new AgentError(e.Code, e.Message); }
        Table.CheckInstance(spec.InstanceId);
        var recipe = GoalRecipes.Find(spec.RecipeId)!;
        GoalRunRecord record;
        try
        {
            (record, _) = Table.Admit(spec, () => CreateRun(spec, recipe));
        }
        catch (GoalError e) { throw new AgentError(e.Code, e.Message); }
        record.Done.Wait();
        var machine = record.Machine!;
        var data = Summary(record, machine);
        return machine.State switch
        {
            GoalState.Confirmed or GoalState.AlreadySatisfied => data,
            GoalState.Timeout => throw new AgentError("GOAL_TIMEOUT", "goal timed out before the trigger fired", null, data),
            GoalState.Aborted => throw new AgentError("GOAL_ABORTED", "goal run aborted: " + (machine.Reason ?? "aborted"), null, data),
            GoalState.Unconfirmed => throw new AgentError("GOAL_UNCONFIRMED", "success not observed", null, data),
            GoalState.CleanupFailed => throw new AgentError("GOAL_CLEANUP_FAILED", "goal run cleanup failed: " + (machine.Reason ?? "cleanup-failed"), null, data),
            _ => throw new AgentError("GOAL_ABORTED", "goal run ended in state " + GoalStateNames.Of(machine.State), null, data),
        };
    }

    /// <summary>The Admit factory: validates the environment, takes the
    /// single slot, secures the event cursor BEFORE registering, registers
    /// the dedicated watches, builds the machine and starts its runner.
    /// Runs under the table lock; every step is fast and non-blocking.</summary>
    private static GoalRunRecord CreateRun(GoalRunSpec spec, GoalRecipe recipe)
    {
        var clock = new SystemGoalClock();
        var env = new GoalEnv(spec, recipe, clock);
        env.ValidateTargetAndDetectors();
        string? busy = TryAcquireSlot(env);
        if (busy != null)
            throw new GoalError("GOAL_BUSY", busy);
        GoalRunMachine? machine = null;
        env.Attach(() => ReleaseSlot(env), () => machine?.CancelRequested ?? false);
        long cursor = env.EventNext;
        env.RegisterDedicated();
        machine = new GoalRunMachine(spec, recipe, env, clock,
            env.TriggerWatchId, env.SuccessWatchId, env.StopWatchId, cursor);
        var record = new GoalRunRecord
        {
            Owner = spec.Owner, RunId = spec.RunId, Canonical = spec.Canonical(), Spec = spec,
            Machine = machine,
        };
        lock (SlotGate) _activeRecord = record;
        var runner = new Thread(() => RunLoop(record, machine))
        { IsBackground = true, Name = "goal:" + spec.RunId };
        runner.Start();
        return record;
    }

    private static void RunLoop(GoalRunRecord record, GoalRunMachine machine)
    {
        try
        {
            machine.Start();
            while (!machine.IsTerminal)
            {
                machine.Tick();
                if (!machine.IsTerminal) Thread.Sleep(2);
            }
        }
        catch (Exception ex)
        {
            Server.Log("goal-run", $"runner fault runId={record.RunId}: {ex.Message}", false, ex.GetType().Name);
            try { machine.CancelRequested = true; machine.Tick(); } catch { }
        }
        finally
        {
            Table.Complete(record);
            record.Done.Set();
        }
    }

    private static string? TryAcquireSlot(GoalEnv env)
    {
        lock (SlotGate)
        {
            if (_slotTaken) return "another goal run is active";
            if (LiveWatch.ActiveSession != null) return "a watch-live session is active";
            if (WatchOps.GoalConflict() is string conflict) return conflict;
            if (Server.DesktopBusyProbe()) return "a desktop operation is in progress";
            _slotTaken = true;
            _activeEnv = env;
            return null;
        }
    }

    private static void ReleaseSlot(GoalEnv env)
    {
        lock (SlotGate)
        {
            if (ReferenceEquals(_activeEnv, env))
            {
                _activeEnv = null;
                _activeRecord = null;
                _slotTaken = false;
            }
        }
    }

    private static JsonNode HandleQuery(JsonObject req, bool cancel)
    {
        GoalQuerySpec query;
        try { query = GoalQuerySpec.Parse(req); }
        catch (GoalError e) { throw new AgentError(e.Code, e.Message); }
        Table.CheckInstance(query.InstanceId);
        GoalRunRecord record;
        try { record = Table.Lookup(query.Owner, query.RunId); }
        catch (GoalError e) { throw new AgentError(e.Code, e.Message); }
        var machine = record.Machine!;
        if (cancel && !machine.IsTerminal)
        {
            machine.CancelRequested = true;
            return new JsonObject
            {
                ["runId"] = record.RunId,
                ["state"] = "cancelling",
                ["inputs"] = machine.Inputs,
                ["elapsedMs"] = machine.ElapsedMs,
                ["evidenceId"] = EvidenceId(record),
            };
        }
        var data = Summary(record, machine);
        if (!machine.IsTerminal && machine.CancelRequested) data["state"] = "cancelling";
        return data;
    }

    private static string EvidenceId(GoalRunRecord record) => $"{InstanceId}/{record.RunId}";

    private static JsonObject Summary(GoalRunRecord record, GoalRunMachine machine)
    {
        var data = new JsonObject
        {
            ["runId"] = record.RunId,
            ["state"] = GoalStateNames.Of(machine.State),
            ["inputs"] = machine.Inputs,
            ["elapsedMs"] = machine.ElapsedMs,
            ["evidenceId"] = EvidenceId(record),
        };
        if (machine.Met != null) data["met"] = machine.Met;
        if (machine.FireSeq >= 0) data["fireSeq"] = machine.FireSeq;
        if (machine.OutcomeSeq is long outcomeSeq) data["outcomeSeq"] = outcomeSeq;
        if (machine.Missing != null) data["missing"] = machine.Missing;
        if (machine.IsTerminal && machine.State is not (GoalState.Confirmed or GoalState.AlreadySatisfied))
            data["last"] = machine.LastState;
        if (machine.Reason != null) data["reason"] = machine.Reason;
        if (machine.IsTerminal)
        {
            string? code = machine.State switch
            {
                GoalState.Timeout => "GOAL_TIMEOUT",
                GoalState.Aborted => "GOAL_ABORTED",
                GoalState.Unconfirmed => "GOAL_UNCONFIRMED",
                GoalState.CleanupFailed => "GOAL_CLEANUP_FAILED",
                _ => null,
            };
            if (code != null) data["code"] = code;
        }
        return data;
    }
}
