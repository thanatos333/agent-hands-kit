using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DesktopAgent;

// Called under FollowProgram's lock. A stage is a measured position goal,
// a dwell duration and a correction limit. It cannot send desktop input.
internal sealed class FollowStages
{
    private readonly record struct Stage(int Radius, int HoldMs, int Step);
    private readonly Stage[] _stages;
    private int _index;
    private long? _entered;
    internal Action<int, bool>? Changed;
    internal bool Complete => _index == _stages.Length;
    internal int Number => Math.Min(_index + 1, _stages.Length);

    internal FollowStages(JsonNode? config, int limit)
    {
        if (config is not JsonArray { Count: >= 1 and <= 8 } array)
            throw new AgentError("BAD_ARGUMENT", "follow.stages requires 1..8 stages");
        _stages = new Stage[array.Count];
        for (int i = 0; i < array.Count; ++i)
        {
            if (array[i] is not JsonObject entry)
                throw new AgentError("BAD_ARGUMENT", "each follow stage must be an object");
            foreach (var pair in entry)
                if (pair.Key is not ("withinPx" or "holdMs" or "stepPx"))
                    throw new AgentError("BAD_ARGUMENT", $"unknown follow stage option '{pair.Key}'");
            int Read(string key, int max)
            {
                if (entry[key] is JsonValue v && v.TryGetValue<int>(out int n) && n >= 1 && n <= max)
                    return n;
                throw new AgentError("BAD_ARGUMENT", $"follow.stages[{i}].{key} must be an integer 1..{max}");
            }
            _stages[i] = new(Read("withinPx", i == 0 ? 4096 : _stages[i-1].Radius),
                Read("holdMs", 10000), Read("stepPx", limit));
        }
    }

    private void Move(int index)
    {
        _entered = null;
        if (index == _index) return;
        _index = index;
        Changed?.Invoke(Number, Complete);
    }

    internal void Reset() => Move(0);

    internal int Update(double error, long at)
    {
        // Retreat until every already completed radius still holds.
        int next = _index;
        while (next > 0 && error > _stages[next - 1].Radius) --next;
        if (next != _index) Move(next);
        if (Complete) return _stages[^1].Step;
        var stage = _stages[_index];
        if (error > stage.Radius) _entered = null;
        else if (_entered == null) _entered = at;
        else if (Stopwatch.GetElapsedTime(_entered.Value, at).TotalMilliseconds >= stage.HoldMs)
            Move(_index + 1);
        return _stages[Number - 1].Step;
    }
}
