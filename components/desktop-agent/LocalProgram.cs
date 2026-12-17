using System.Text.Json.Nodes;
using static DesktopAgent.LocalChoice;

namespace DesktopAgent;

// Compile the entire graph before observing the desktop. Only a condition
// timeout can take a recovery edge. Failed inputs are never replayed.
internal sealed class LocalProgram
{
    private sealed record State(LocalChoice Choice, string[] Next, string? Timeout, int Limit);
    private readonly Dictionary<string, State> states = new();
    private readonly string start;
    private readonly int duration, transitions, budget, interval;
    private readonly JsonObject? interrupt, pause;
    internal IEnumerable<JsonObject> Actions => states.Values.SelectMany(s => s.Choice.Cases).Select(c => c.Step!);
    internal bool Acting => states.Values.Any(s => s.Choice.NeedsTarget);

    internal LocalProgram(JsonObject spec)
    {
        Keys(spec, "states", "start", "maxMs", "maxSteps", "maxInputs", "intervalMs", "interrupt", "pauseWhile");
        start = Text(spec["start"]);
        duration = Number(spec, "maxMs", 5000, 30000);
        transitions = Number(spec, "maxSteps", 32, 512);
        budget = Number(spec, "maxInputs", 0, 128);
        interval = Number(spec, "intervalMs", 20, 1000);
        if (duration == 0 || transitions == 0 || interval < 4)
            throw new ArgumentException("positive limits and intervalMs >= 4 required");
        if (spec.ContainsKey("interrupt"))
        {
            interrupt = spec["interrupt"] as JsonObject ?? throw new ArgumentException("invalid interrupt");
            ValidateCondition(interrupt, 0);
        }
        if (spec.ContainsKey("pauseWhile"))
        {
            pause = spec["pauseWhile"] as JsonObject ?? throw new ArgumentException("invalid pauseWhile");
            ValidateCondition(pause, 0);
        }
        if (spec["states"] is not JsonObject { Count: >= 1 and <= 32 } map || !map.ContainsKey(start))
            throw new ArgumentException("expected 1..32 states including start");
        string Target(JsonNode? node)
        {
            var id = Text(node);
            return id == "done" || map.ContainsKey(id) ? id : throw new ArgumentException($"unknown state {id}");
        }
        foreach (var (id, node) in map)
        {
            if (id == "done" || string.IsNullOrWhiteSpace(id) || id.Length > 64 || node is not JsonObject state)
                throw new ArgumentException("invalid or reserved state name");
            Keys(state, "cases", "timeoutMs", "stableMs", "onTimeout", "maxVisits");
            int limit = Number(state, "maxVisits", transitions, 512);
            var copy = (JsonObject)state.DeepClone();
            copy.Remove("maxVisits");
            string? recovery = copy.Remove("onTimeout", out var edge) ? Target(edge) : null;
            if (recovery == "done") throw new ArgumentException("timeout cannot signal success");
            if (limit == 0 || copy["cases"] is not JsonArray { Count: >= 1 and <= 16 } cases)
                throw new ArgumentException("expected cases and positive maxVisits");
            var targets = new string[cases.Count];
            for (int i = 0; i < cases.Count; i++)
            {
                if (cases[i] is not JsonObject arm || !arm.Remove("next", out var next))
                    throw new ArgumentException("every case requires next");
                targets[i] = Target(next);
            }
            var choice = new LocalChoice(copy, true);
            foreach (var arm in choice.Cases)
            {
                var step = arm.Step!;
                if ((string?)step["do"] is not ("noop" or "key" or "hold") || step.ContainsKey("expect") ||
                    (int?)step["ms"] > 250 || ((string?)step["chord"])?.Length > 64)
                    throw new ArgumentException("use noop, key or hold <= 250ms and verify in the next state");
            }
            states.Add(id, new(choice, targets, recovery, limit));
        }
        if (Acting && budget == 0) throw new ArgumentException("acting programs need maxInputs");
    }

    private sealed class Paused : Exception { }
    private sealed class Halt(string reason) : Exception(reason);
    internal JsonObject Run(Func<long> elapsed, Action<int> sleep, Action<Action> guarded,
        Func<JsonObject, bool> matches, Action<JsonObject> send, bool dry)
    {
        string current = start;
        int steps = 0, inputs = 0, recovered = 0, pauses = 0;
        var visits = new Dictionary<string, int>();
        JsonObject Result(string reason) => new()
        {
            ["completed"] = reason == "done", ["reason"] = reason, ["state"] = current,
            ["steps"] = steps, ["inputs"] = inputs, ["recoveries"] = recovered, ["pauses"] = pauses,
            ["elapsedMs"] = elapsed(), ["dryRun"] = dry
        };
        void Check()
        {
            if (elapsed() >= duration) throw new Halt("deadline");
            if (interrupt != null && matches(interrupt)) throw new Halt("interrupt");
            if (pause != null && matches(pause)) throw new Paused();
        }
        void Sleep(int ms)
        {
            long left = duration - elapsed();
            if (left <= 0) throw new Halt("deadline");
            sleep((int)Math.Min(ms, left));
        }
        try
        {
            while (current != "done")
            {
                var state = states[current];
                if (steps >= transitions) return Result("maxSteps");
                if ((visits[current] = visits.GetValueOrDefault(current) + 1) > state.Limit) return Result("maxVisits");
                try
                {
                    long began = elapsed();
                int index = state.Choice.Select(() =>
                {
                    int found = -1;
                    guarded(() => { Check(); found = state.Choice.FirstMatch(matches); });
                    return found;
                }, () => elapsed() - began, Sleep, interval);
                if (elapsed() >= duration) return Result("deadline");
                if (index < 0)
                {
                    if (state.Timeout == null) return Result("timeout");
                    current = state.Timeout;
                    recovered++;
                }
                else
                {
                    var step = state.Choice.Cases[index].Step!;
                    if ((string?)step["do"] != "noop")
                    {
                        if (inputs >= budget) return Result("maxInputs");
                        guarded(() =>
                        {
                            Check();
                            if (state.Choice.FirstMatch(matches) != index) throw new Halt("changed");
                            if (elapsed() + ((int?)step["ms"] ?? 0) >= duration) throw new Halt("deadline");
                            if (!dry) send(step);
                            inputs++;
                        });
                    }
                    current = state.Next[index];
                }
                }
                catch (Paused)
                {
                    // Pause consumes the global time budget but never retains
                    // a pre-pause decision or its stability timer.
                    pauses++;
                    visits[current]--;
                    Sleep(interval);
                    continue;
                }
                steps++;
                if (current != "done" && steps < transitions) Sleep(interval);
            }
            return Result("done");
        }
        catch (Halt halt) { return Result(halt.Message); }
    }
}
