using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>SPEC-1 offline tests: the goal-run request parser (strict keys,
/// ranges, required values), the detector-requirement rules, the run state
/// machine on a virtual clock with a scripted environment, and the per-boot
/// run table (idempotent resend, conflict, eviction, capacity). No desktop:
/// everything here is pure.</summary>
internal static class GoalCoreTests
{
    private static JsonObject ValidRun() => new()
    {
        ["action"] = "goal-run",
        ["instanceId"] = "bootT",
        ["runId"] = "r1",
        ["owner"] = "o1",
        ["hwnd"] = 123,
        ["recipe"] = "gym-enter-v1",
        ["trigger"] = "door",
        ["success"] = "inside",
        ["maxInputs"] = 1,
    };

    private static bool BadRun(JsonObject req, string code = "BAD_ARGUMENT")
    {
        try { GoalRunSpec.ParseRun(req); return false; }
        catch (GoalError e) { return e.Code == code; }
    }

    private static GoalRunSpec Spec(string? stop = null, int deadline = 5000, int within = 1500, int settle = 250) =>
        new("bootT", "r1", "o1", 123, "gym-enter-v1", "door", "inside", stop, deadline, within, settle, 1);

    private sealed class FakeEnv : IGoalEnv
    {
        public readonly VirtualGoalClock Clock = new();
        public readonly Dictionary<string, DetSnap> Snaps = new();
        public readonly Dictionary<string, bool?> Truth = new();
        private readonly List<GoalEvent> _events = new();
        private long _nextSeq = 1;
        public int DroppedNext;
        public readonly Queue<SendStatus> PollScript = new();
        public int BeginSendCalls, AbortSendCalls, UnregisterCalls, ReleaseSlotCalls, ReleaseAllCalls;
        public int HeldKeys;
        public bool ReleaseWorks = true;

        public void SetDet(string id, string version, string state, bool threshold = true, bool fire = false)
            => Snaps[id] = new DetSnap(true, version, state, threshold, fire);

        public long Fire(string watchId)
        {
            var ev = new GoalEvent(_nextSeq++, "fire", watchId);
            _events.Add(ev);
            return ev.Seq;
        }

        public DetSnap Probe(string detId) => Snaps.TryGetValue(detId, out var s) ? s : DetSnap.Missing;
        public bool? Observe(string detId) => Truth.TryGetValue(detId, out var v) ? v : null;
        public long EventNext => _nextSeq;

        public GoalEventPage ReadEvents(long cursor)
        {
            var list = _events.Where(e => e.Seq >= cursor).ToList();
            int dropped = DroppedNext; DroppedNext = 0;
            return new GoalEventPage(list, _nextSeq, dropped);
        }

        public void BeginSend() => BeginSendCalls++;
        public SendStatus PollSend() => PollScript.Count > 0 ? PollScript.Dequeue() : SendStatus.PendingStatus;
        public void AbortSend() { AbortSendCalls++; if (ReleaseWorks) HeldKeys = 0; }
        public void UnregisterDedicated() => UnregisterCalls++;
        public void ReleaseSlot() => ReleaseSlotCalls++;
        public int HeldKeyCount() => HeldKeys;
        public void ReleaseAllKeys() { ReleaseAllCalls++; if (ReleaseWorks) HeldKeys = 0; }
    }

    private static (GoalRunMachine M, FakeEnv Env) NewRun(FakeEnv? env = null, GoalRunSpec? spec = null)
    {
        env ??= new FakeEnv();
        spec ??= Spec(spec?.StopDet);
        env.SetDet("door", "v1", "armed", fire: true);
        env.SetDet("inside", "v1", "calibrated");
        if (spec.StopDet != null) env.SetDet(spec.StopDet, "v1", "calibrated");
        var m = new GoalRunMachine(spec, GoalRecipes.GymEnterV1, env, env.Clock,
            "goal:r1:t", "goal:r1:s", spec.StopDet != null ? "goal:r1:x" : null, env.EventNext);
        return (m, env);
    }

    private static SendStatus Sent(FakeEnv env) => new(SendPhase.Sent, env.Clock.NowMs, env.EventNext, null);
    private static SendStatus Released(FakeEnv env) => new(SendPhase.Released, env.Clock.NowMs, env.EventNext, null);

    internal static void Run(Action<string, bool> check)
    {
        // ---- parser: valid forms and defaults
        {
            var s = GoalRunSpec.ParseRun(ValidRun());
            check("goal parse full valid", s.RunId == "r1" && s.Hwnd == 123 && s.DeadlineMs == 5000 && s.WithinMs == 1500 && s.SettleMs == 250 && s.StopDet == null);
            var full = ValidRun(); full["deadlineMs"] = 8000; full["withinMs"] = 2000; full["settleMs"] = 100; full["stopDet"] = "sign";
            var s2 = GoalRunSpec.ParseRun(full);
            check("goal parse explicit values", s2.DeadlineMs == 8000 && s2.WithinMs == 2000 && s2.SettleMs == 100 && s2.StopDet == "sign");
            var withDefaults = ValidRun(); withDefaults["deadlineMs"] = 5000; withDefaults["withinMs"] = 1500; withDefaults["settleMs"] = 250;
            check("goal canonical: defaults equal explicit", GoalRunSpec.ParseRun(ValidRun()).Canonical() == GoalRunSpec.ParseRun(withDefaults).Canonical());
            check("goal canonical: different within differs", GoalRunSpec.ParseRun(ValidRun()).Canonical() != GoalRunSpec.ParseRun(full).Canonical());
        }

        // ---- parser: rejections (all BAD_ARGUMENT, before any side effect)
        {
            var r = ValidRun(); r["bogus"] = 1;
            check("goal parse unknown key rejected", BadRun(r));
            foreach (var key in new[] { "instanceId", "runId", "owner", "hwnd", "recipe", "trigger", "success", "maxInputs" })
            {
                var q = ValidRun(); q.Remove(key);
                check($"goal parse missing {key} rejected", BadRun(q));
            }
            var m2 = ValidRun(); m2["maxInputs"] = 2;
            check("goal parse maxInputs=2 rejected", BadRun(m2));
            var m0 = ValidRun(); m0["maxInputs"] = 0;
            check("goal parse maxInputs=0 rejected", BadRun(m0));
            var sp = ValidRun(); sp["runId"] = "a b";
            check("goal parse runId with space rejected", BadRun(sp));
            var lng = ValidRun(); lng["runId"] = new string('a', 65);
            check("goal parse runId 65 chars rejected", BadRun(lng));
            var ok64 = ValidRun(); ok64["runId"] = new string('a', 64);
            check("goal parse runId 64 chars ok", !BadRun(ok64));
            var h0 = ValidRun(); h0["hwnd"] = 0;
            check("goal parse hwnd 0 rejected", BadRun(h0));
            var hn = ValidRun(); hn["hwnd"] = -5;
            check("goal parse hwnd negative rejected", BadRun(hn));
            var hs = ValidRun(); hs["hwnd"] = "123";
            check("goal parse hwnd string rejected", BadRun(hs));
            var d1 = ValidRun(); d1["deadlineMs"] = 499;
            check("goal parse deadlineMs 499 rejected", BadRun(d1));
            var d2 = ValidRun(); d2["deadlineMs"] = 15001;
            check("goal parse deadlineMs 15001 rejected", BadRun(d2));
            var d3 = ValidRun(); d3["deadlineMs"] = 5000.5;
            check("goal parse deadlineMs fractional rejected", BadRun(d3));
            var w1 = ValidRun(); w1["withinMs"] = 99;
            check("goal parse withinMs 99 rejected", BadRun(w1));
            var w2 = ValidRun(); w2["withinMs"] = 5001;
            check("goal parse withinMs 5001 rejected", BadRun(w2));
            var t1 = ValidRun(); t1["settleMs"] = -1;
            check("goal parse settleMs -1 rejected", BadRun(t1));
            var t2 = ValidRun(); t2["settleMs"] = 1001;
            check("goal parse settleMs 1001 rejected", BadRun(t2));
            var eq = ValidRun(); eq["success"] = "door";
            check("goal parse trigger==success rejected", BadRun(eq));
            var se = ValidRun(); se["stopDet"] = "door";
            check("goal parse stopDet==trigger rejected", BadRun(se));
            var se2 = ValidRun(); se2["stopDet"] = "inside";
            check("goal parse stopDet==success rejected", BadRun(se2));
            var ur = ValidRun(); ur["recipe"] = "gym-enter-v2";
            check("goal parse unknown recipe rejected", BadRun(ur));
            var bd = ValidRun(); bd["trigger"] = "a b";
            check("goal parse bad detector id rejected", BadRun(bd));
            var bl = ValidRun(); bl["trigger"] = new string('a', 41);
            check("goal parse detector id 41 chars rejected", BadRun(bl));
        }

        // ---- query parser
        {
            var q = GoalQuerySpec.Parse(new JsonObject { ["action"] = "goal-status", ["instanceId"] = "bootT", ["owner"] = "o1", ["runId"] = "r1" });
            check("goal query parse valid", q.RunId == "r1" && q.Owner == "o1");
            bool BadQ(JsonObject o) { try { GoalQuerySpec.Parse(o); return false; } catch (GoalError e) { return e.Code == "BAD_ARGUMENT"; } }
            check("goal query missing owner rejected", BadQ(new JsonObject { ["instanceId"] = "bootT", ["runId"] = "r1" }));
            check("goal query unknown key rejected", BadQ(new JsonObject { ["instanceId"] = "bootT", ["owner"] = "o1", ["runId"] = "r1", ["x"] = 1 }));
            check("goal query bad runId rejected", BadQ(new JsonObject { ["instanceId"] = "bootT", ["owner"] = "o1", ["runId"] = "a b" }));
        }

        // ---- detector requirement rules
        {
            var spec = Spec("sign");
            var armed = new DetSnap(true, "v1", "armed", true, true);
            var cal = new DetSnap(true, "v1", "calibrated", true, false);
            string? Code(Action a) { try { a(); return null; } catch (GoalError e) { return e.Code; } }
            check("goal validation ok", Code(() => GoalValidation.CheckDetectors(spec, armed, cal, cal)) == null);
            check("goal validation trigger missing", Code(() => GoalValidation.CheckDetectors(spec, DetSnap.Missing, cal, cal)) == "BAD_ARGUMENT");
            check("goal validation trigger uncalibrated", Code(() => GoalValidation.CheckDetectors(spec, new DetSnap(true, "v1", "draft", false, false), cal, cal)) == "DETECTOR_UNCALIBRATED");
            check("goal validation trigger stale", Code(() => GoalValidation.CheckDetectors(spec, new DetSnap(true, "v1", "stale", true, true), cal, cal)) == "DETECTOR_STALE");
            check("goal validation trigger no fire rights", Code(() => GoalValidation.CheckDetectors(spec, new DetSnap(true, "v1", "armed", true, false), cal, cal)) == "DETECTOR_NO_FIRE_RIGHTS");
            check("goal validation trigger not armed", Code(() => GoalValidation.CheckDetectors(spec, new DetSnap(true, "v1", "calibrated", true, true), cal, cal)) == "DETECTOR_NOT_ARMED");
            check("goal validation success missing", Code(() => GoalValidation.CheckDetectors(spec, armed, DetSnap.Missing, cal)) == "BAD_ARGUMENT");
            check("goal validation success uncalibrated", Code(() => GoalValidation.CheckDetectors(spec, armed, new DetSnap(true, "v1", "sampled", false, false), cal)) == "DETECTOR_UNCALIBRATED");
            check("goal validation success stale", Code(() => GoalValidation.CheckDetectors(spec, armed, new DetSnap(true, "v1", "stale", true, false), cal)) == "DETECTOR_STALE");
            check("goal validation success shadow ok", Code(() => GoalValidation.CheckDetectors(spec, armed, new DetSnap(true, "v1", "shadow", true, false), cal)) == null);
            check("goal validation stop uncalibrated", Code(() => GoalValidation.CheckDetectors(spec, armed, cal, new DetSnap(true, "v1", "draft", false, false))) == "DETECTOR_UNCALIBRATED");
        }

        // ---- machine: already-satisfied at accept (inputs=0)
        {
            var (m, env) = NewRun();
            env.Truth["inside"] = true;
            m.Start();
            check("goal already-satisfied at start", m.State == GoalState.AlreadySatisfied && m.Inputs == 0 && env.BeginSendCalls == 0);
            check("goal already-satisfied cleanup done", env.UnregisterCalls == 1 && env.ReleaseSlotCalls == 1 && m.Met == "inside");
        }

        // ---- machine: stop at accept wins over success
        {
            var (m, env) = NewRun(spec: Spec("sign"));
            env.Truth["sign"] = true; env.Truth["inside"] = true;
            m.Start();
            check("goal stop-at-start beats success", m.State == GoalState.Aborted && m.Reason == "stop-condition" && m.Inputs == 0);
        }

        // ---- machine: normal path, confirmed by a post-send fire event
        {
            var (m, env) = NewRun();
            m.Start();
            check("goal armed after start", m.State == GoalState.Armed);
            long fireSeq = env.Fire("goal:r1:t");
            m.Tick();
            check("goal fire starts the send", m.State == GoalState.Settling && env.BeginSendCalls == 1 && m.FireSeq == fireSeq);
            env.PollScript.Enqueue(Sent(env));
            m.Tick();
            check("goal dispatch observed = sent, 1 input", m.State == GoalState.Sent && m.Inputs == 1);
            env.PollScript.Enqueue(Released(env));
            long outSeq = env.Fire("goal:r1:s");
            m.Tick();
            check("goal confirmed by post-send success event", m.State == GoalState.Confirmed && m.OutcomeSeq == outSeq && m.Met == "inside");
            check("goal confirmed cleanup: registrations and slot released", env.UnregisterCalls == 1 && env.ReleaseSlotCalls == 1 && env.HeldKeys == 0);
        }

        // ---- machine: confirmed by a fresh post-send observation (no event)
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(Sent(env)); m.Tick();
            env.PollScript.Enqueue(Released(env)); m.Tick();
            check("goal verifying after release", m.State == GoalState.Verifying);
            env.Truth["inside"] = true;
            m.Tick();
            check("goal confirmed by fresh observation", m.State == GoalState.Confirmed && m.OutcomeSeq == null && m.Inputs == 1);
        }

        // ---- machine: a success event from BEFORE the send does not confirm
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:s");           // success edge while merely armed would end the run,
            m.Tick();                        // so use the settling window instead below
            check("goal success edge while armed = already-satisfied", m.State == GoalState.AlreadySatisfied && m.Inputs == 0);
        }
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick(); // settling
            env.Fire("goal:r1:s");           // success edge during settle: pre-send evidence
            env.PollScript.Enqueue(Sent(env));
            m.Tick();                        // -> Sent; the settle-time edge must not confirm
            check("goal settle-time success edge does not confirm", m.State == GoalState.Sent);
            env.PollScript.Enqueue(Released(env));
            m.Tick();                        // -> Verifying; observation is null, event was pre-send
            env.Clock.Advance(1501);
            m.Tick();
            check("goal pre-send evidence only = unconfirmed", m.State == GoalState.Unconfirmed && m.Inputs == 1 && m.Missing == "inside" && m.LastState == "sent");
        }

        // ---- machine: timeout with no signal
        {
            var (m, env) = NewRun();
            m.Start();
            env.Clock.Advance(4999); m.Tick();
            check("goal still armed before deadline", m.State == GoalState.Armed);
            env.Clock.Advance(1); m.Tick();
            check("goal timeout at deadline", m.State == GoalState.Timeout && m.Inputs == 0 && m.Missing == "door" && env.BeginSendCalls == 0);
        }

        // ---- machine: fire too late to fit settle+press+within -> never sent
        {
            var (m, env) = NewRun(spec: Spec(null, deadline: 2000, within: 1500, settle: 250));
            m.Start();
            env.Clock.Advance(300); // remaining 1700 < 250+80+1500=1830
            env.Fire("goal:r1:t"); m.Tick();
            check("goal late fire does not send", m.State == GoalState.Armed && env.BeginSendCalls == 0 && m.Inputs == 0);
            env.Clock.Advance(1700); m.Tick();
            check("goal late fire ends as timeout, 0 inputs", m.State == GoalState.Timeout && m.Inputs == 0);
        }

        // ---- machine: stop fires while armed
        {
            var (m, env) = NewRun(spec: Spec("sign"));
            m.Start();
            env.Fire("goal:r1:x"); m.Tick();
            check("goal stop fire while armed aborts", m.State == GoalState.Aborted && m.Reason == "stop-condition" && m.Inputs == 0);
        }

        // ---- machine: stop during verifying beats simultaneous success
        {
            var (m, env) = NewRun(spec: Spec("sign"));
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(Sent(env)); m.Tick();
            env.PollScript.Enqueue(Released(env)); m.Tick();
            env.Truth["sign"] = true; env.Truth["inside"] = true;
            m.Tick();
            check("goal stop+success together is not success", m.State == GoalState.Aborted && m.Reason == "stop-condition" && m.Inputs == 1);
        }

        // ---- machine: cancel while armed / while settling
        {
            var (m, env) = NewRun();
            m.Start();
            m.CancelRequested = true; m.Tick();
            check("goal cancel while armed", m.State == GoalState.Aborted && m.Reason == "cancelled" && m.Inputs == 0 && env.UnregisterCalls == 1);
        }
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            m.CancelRequested = true; m.Tick();
            check("goal cancel while settling cancels the send", m.State == GoalState.Aborted && m.Reason == "cancelled" && env.AbortSendCalls >= 1 && m.Inputs == 0);
        }

        // ---- machine: pre-send guard outcomes
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(new SendStatus(SendPhase.AbortedBeforeSend, -1, -1, "goal:success-already"));
            m.Tick();
            check("goal blocked by success at send = already-satisfied", m.State == GoalState.AlreadySatisfied && m.Inputs == 0);
        }
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(new SendStatus(SendPhase.AbortedBeforeSend, -1, -1, "WINDOW_NOT_FOREGROUND"));
            m.Tick();
            check("goal blocked by focus loss = aborted", m.State == GoalState.Aborted && m.Reason == "WINDOW_NOT_FOREGROUND" && m.Inputs == 0);
        }
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(Sent(env)); m.Tick();
            env.PollScript.Enqueue(new SendStatus(SendPhase.AbortedAfterSend, env.Clock.NowMs, env.EventNext, "goal:stop"));
            m.Tick();
            check("goal stop during key hold = aborted after send", m.State == GoalState.Aborted && m.Reason == "stop-condition" && m.Inputs == 1);
        }

        // ---- machine: release failure and cleanup failure
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(Sent(env)); m.Tick();
            env.PollScript.Enqueue(new SendStatus(SendPhase.ReleaseFailed, env.Clock.NowMs, env.EventNext, null));
            m.Tick();
            check("goal release failure = cleanup-failed", m.State == GoalState.CleanupFailed && m.Inputs == 1);
        }
        {
            var (m, env) = NewRun();
            env.ReleaseWorks = false;
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(Sent(env)); m.Tick();
            env.HeldKeys = 1;
            env.PollScript.Enqueue(Released(env)); m.Tick();
            env.Truth["inside"] = true; m.Tick();
            check("goal unprovable key release overrides confirm", m.State == GoalState.CleanupFailed && m.Underlying == GoalState.Confirmed && env.ReleaseAllCalls >= 1);
        }

        // ---- machine: guard loss (detector changed / removed mid-run)
        {
            var (m, env) = NewRun();
            m.Start();
            env.SetDet("door", "v2", "armed", fire: true);
            m.Tick();
            check("goal detector redefinition aborts", m.State == GoalState.Aborted && m.Reason == "guard-lost" && m.Inputs == 0);
        }
        {
            var (m, env) = NewRun();
            m.Start();
            env.Snaps.Remove("inside");
            m.Tick();
            check("goal detector removal aborts", m.State == GoalState.Aborted && m.Reason == "guard-lost");
        }

        // ---- machine: history gap while armed
        {
            var (m, env) = NewRun();
            m.Start();
            env.DroppedNext = 3;
            m.Tick();
            check("goal history gap aborts", m.State == GoalState.Aborted && m.Reason == "event-history-gap" && m.Inputs == 0);
        }

        // ---- machine: other watches on the same detectors are ignored
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("w9:door"); env.Fire("someone:else");
            m.Tick();
            check("goal ignores other watches' fires", m.State == GoalState.Armed && env.BeginSendCalls == 0);
        }

        // ---- machine: unconfirmed when the success never comes
        {
            var (m, env) = NewRun();
            m.Start();
            env.Fire("goal:r1:t"); m.Tick();
            env.PollScript.Enqueue(Sent(env)); m.Tick();
            env.PollScript.Enqueue(Released(env)); m.Tick();
            env.Clock.Advance(1501); m.Tick();
            check("goal unconfirmed after within window", m.State == GoalState.Unconfirmed && m.Inputs == 1 && m.Missing == "inside");
        }

        // ---- table: admission, idempotency, conflict
        {
            var table = new GoalTable("bootT");
            table.CheckInstance("bootT");
            string? code = null;
            try { table.CheckInstance("bootOld"); } catch (GoalError e) { code = e.Code; }
            check("table wrong instance", code == "GOAL_INSTANCE_CHANGED");

            int factoryCalls = 0;
            GoalRunRecord Factory(GoalRunSpec s) { factoryCalls++; return new GoalRunRecord { Owner = s.Owner, RunId = s.RunId, Canonical = s.Canonical(), Spec = s }; }
            var spec = Spec();
            var (r1, c1) = table.Admit(spec, () => Factory(spec));
            var (r2, c2) = table.Admit(spec, () => Factory(spec));
            check("table identical resend attaches to one execution", c1 && !c2 && ReferenceEquals(r1, r2) && factoryCalls == 1);
            var different = Spec(null, within: 2000);
            code = null;
            try { table.Admit(different, () => Factory(different)); } catch (GoalError e) { code = e.Code; }
            check("table different content same id = conflict", code == "GOAL_ID_CONFLICT");
            var otherOwner = new GoalRunSpec("bootT", "r1", "o2", 123, "gym-enter-v1", "door", "inside", null, 5000, 1500, 250, 1);
            var (_, c3) = table.Admit(otherOwner, () => Factory(otherOwner));
            check("table same runId under another owner is separate", c3);
            code = null;
            try { table.Lookup("o1", "nope"); } catch (GoalError e) { code = e.Code; }
            check("table unknown id = not found", code == "GOAL_NOT_FOUND");
            code = null;
            try { table.Lookup("o9", "r1"); } catch (GoalError e) { code = e.Code; }
            check("table other owner's id = not found", code == "GOAL_NOT_FOUND");
        }

        // ---- table: 100 simultaneous identical resends -> one execution
        {
            var table = new GoalTable("bootT");
            var spec = Spec();
            int factoryCalls = 0;
            var records = new GoalRunRecord?[100];
            Parallel.For(0, 100, i =>
            {
                var (rec, _) = table.Admit(spec, () =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    return new GoalRunRecord { Owner = spec.Owner, RunId = spec.RunId, Canonical = spec.Canonical(), Spec = spec };
                });
                records[i] = rec;
            });
            check("table 100 resends = one factory call, one record", factoryCalls == 1 && records.All(r => ReferenceEquals(r, records[0])));
        }

        // ---- table: eviction -> GOAL_EXPIRED, capacity at the tombstone limit
        {
            var table = new GoalTable("bootT");
            GoalRunRecord Make(string id)
            {
                var s = new GoalRunSpec("bootT", id, "o1", 123, "gym-enter-v1", "door", "inside", null, 5000, 1500, 250, 1);
                var (rec, _) = table.Admit(s, () => new GoalRunRecord { Owner = s.Owner, RunId = s.RunId, Canonical = s.Canonical(), Spec = s });
                return rec;
            }
            for (int i = 0; i < 255; i++) table.Complete(Make($"e{i}"));
            var x = Make("x1"); var y = Make("y1");
            table.Complete(x);                       // 256 results
            table.Complete(y);                       // 257th completion evicts e0
            string? code = null;
            try { table.Lookup("o1", "e0"); } catch (GoalError e) { code = e.Code; }
            check("table evicted id = expired", code == "GOAL_EXPIRED");
            check("table surviving result still found", table.Lookup("o1", "e1").RunId == "e1");

            // Churn until the tombstone store is full: each admit+complete
            // evicts one more result. Then a fresh admit must be refused.
            int n = 0;
            string? capCode = null;
            try
            {
                while (true)
                {
                    var rec = Make($"c{n++}");
                    table.Complete(rec);
                    if (n > GoalTable.MaxTombstones + 1000) break;
                }
            }
            catch (GoalError e) { capCode = e.Code; }
            check("table tombstone-full = capacity", capCode == "GOAL_CAPACITY");
        }
    }
}
