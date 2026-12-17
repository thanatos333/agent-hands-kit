using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DesktopAgent;

// A bounded, local shadow controller. The server publishes the correction only.
// The feedback probe applies it to its own markers. On an acting (non-shadow) watch,
// follow.input converts the correction to relative mouse counts (FollowInput) sent
// through the plan scheduler; a shadow watch never sends input.
internal sealed class FollowProgram(int confirmFrames, int maxStepPx, int deadbandPx)
{
    internal readonly record struct Output(string State, double Dx = 0, double Dy = 0)
    {
        // A stale readback must not overwrite an absolute command while paused.
        internal int ApplyX(int previous, double observed) =>
            State == "following" && Dx != 0 ? (int)Math.Round(observed + Dx) : previous;
    }
    private readonly object _gate = new();
    private Output _output = new("waiting");
    private long _last;
    private int _seen;
    private int _recoveries;
    private bool _wasFollowing, _recovering;
    internal Action<string>? Changed;
    internal Action<bool>? AlignmentChanged;
    private int _alignPx, _inRange;
    private bool _aligned;
    private double _errorPx;

    private (int X, int Y, int Radius)? _seed;
    private int _objectId;
    private int _leadFrames;
    private bool _earlyLead;
    private int _maxDecisionMs;
    private bool _boundedGpu;
    internal FollowStages? Stages { get; private set; }
    internal FollowInput? Input { get; private set; }
    internal long GpuDeadline(long acquired) => _boundedGpu
        ? acquired + Stopwatch.Frequency * _maxDecisionMs / 1000 : 0;
    private long _lateObservations;
    private double _leadMs;
    private (double X, double Y, long At) _older, _recent;

    internal static FollowProgram Parse(JsonNode node, bool multi = false, int[]? rect = null, bool acting = false)
    {
        if (node is not JsonObject config) throw new AgentError("BAD_ARGUMENT", "follow must be an object");
        foreach (var field in config)
            if (field.Key is not ("confirmFrames" or "maxStepPx" or "deadbandPx" or "seed" or "leadFrames" or "earlyLead" or "alignPx" or "maxDecisionMs" or "boundedGpu" or "stages" or "input"))
                throw new AgentError("BAD_ARGUMENT", $"unknown follow option '{field.Key}'");
        int maxStep = Read("maxStepPx", 12, 1, 256);
        int confirm = Read("confirmFrames", 3, 2, 6);
        var result = new FollowProgram(confirm, maxStep,
            Read("deadbandPx", 1, 0, 256));
        if (config.TryGetPropertyValue("stages", out var stages))
            result.Stages = new FollowStages(stages, maxStep);
        if (config.TryGetPropertyValue("input", out var input))
        {
            if (!acting)
                throw new AgentError("BAD_ARGUMENT", "follow.input sends mouse input: use it on a watch without \"shadow\":true");
            result.Input = FollowInput.Parse(input);
        }
        else if (acting)
            throw new AgentError("BAD_ARGUMENT", "follow on a non-shadow watch needs follow.input {\"gain\":g} (mouse counts per pixel)");
        result._leadFrames = Read("leadFrames", 0, 1, 3);
        if (config.TryGetPropertyValue("earlyLead", out var early) &&
            (early is not JsonValue enabled || !enabled.TryGetValue<bool>(out result._earlyLead) ||
             result._earlyLead && (confirm != 2 || result._leadFrames == 0)))
            throw new AgentError("BAD_ARGUMENT", "earlyLead must be boolean and requires confirmFrames=2 and leadFrames when enabled");
        result._alignPx = Read("alignPx", 0, 1, 256);
        result._maxDecisionMs = Read("maxDecisionMs", 0, 1, 100);
        if (config.TryGetPropertyValue("boundedGpu", out var bounded) &&
            (bounded is not JsonValue flag || !flag.TryGetValue<bool>(out result._boundedGpu) ||
             result._boundedGpu && result._maxDecisionMs == 0))
            throw new AgentError("BAD_ARGUMENT", "boundedGpu must be boolean and requires maxDecisionMs when enabled");
        if (multi)
        {
            if (config["seed"] is not JsonArray { Count: 3 } seed ||
                seed[0] is not JsonValue a || !a.TryGetValue<int>(out int x) || x < 0 ||
                seed[1] is not JsonValue b || !b.TryGetValue<int>(out int y) || y < 0 ||
                seed[2] is not JsonValue c || !c.TryGetValue<int>(out int r) || r is < 1 or > 65535)
                throw new AgentError("BAD_ARGUMENT", "trackCount with follow requires seed [x,y,radius] in crop pixels");
            if (rect != null && (x >= rect[2] || y >= rect[3]))
                throw new AgentError("BAD_ARGUMENT", "follow.seed center must be inside the detector crop");
            result._seed = (x, y, r);
        }
        else if (config.ContainsKey("seed")) throw new AgentError("BAD_ARGUMENT", "follow.seed requires trackCount");
        return result;

        int Read(string name, int fallback, int min, int max)
        {
            if (!config.TryGetPropertyValue(name, out var value)) return fallback;
            if (value is JsonValue v && v.TryGetValue<int>(out int n) && n >= min && n <= max) return n;
            throw new AgentError("BAD_ARGUMENT", $"follow.{name} must be an integer {min}..{max}");
        }
    }

    private Output Set(Output next)
    {
        bool change = _output.State != next.State;
        _output = next;
        if (change) Changed?.Invoke(next.State);
        return next;
    }

    private Output Lose()
    {
        Stages?.Reset();
        if (_alignPx > 0) CheckAlignment(false);
        _seen = 0;
        _leadMs = 0;
        if (_wasFollowing) _recovering = true;
        return Set(new(_output.State == "waiting" ? "waiting" : "lost"));
    }

    // Require two consecutive actual observations. A predicted hit is insufficient.
    private void CheckAlignment(bool inside)
    {
        _inRange = inside ? Math.Min(2, _inRange + 1) : 0;
        bool aligned = _inRange == 2;
        if (_aligned == aligned) return;
        _aligned = aligned;
        AlignmentChanged?.Invoke(aligned);
    }

    private static bool Stale(long at, long now) => now < at || Stopwatch.GetElapsedTime(at, now).TotalMilliseconds >= 100;

    private bool TooLate(long at, long now)
    {
        if (_maxDecisionMs == 0 || now < at || Stopwatch.GetElapsedTime(at, now).TotalMilliseconds < _maxDecisionMs)
            return false;
        _lateObservations++;
        return true;
    }

    internal Output UpdateGroup(MultiTrack group, long at, long now, double originX, double originY)
    {
        lock (_gate)
        {
            if (_seed is not { } seed || TooLate(at, now) || Stale(at, now)) return Lose();
            var point = group.Select(at, seed.X, seed.Y, seed.Radius, ref _objectId);
            return Update(point, at, now, originX, originY);
        }
    }

    // Estimate cadence only from consecutive visible observations. Never carry
    // velocity through a loss, even when MultiTrack preserves the ID.
    private ColorTrack.Estimate Predict(ColorTrack.Estimate p, long at, long now)
    {
        var first = _older;
        _older = _recent;
        _recent = (p.X, p.Y, at);
        if (_seen < (_earlyLead ? 1 : 2) || p.MaxLeadMs == 0)
        {
            _leadMs = 0;
            return p with { FutureX = p.X, FutureY = p.Y };
        }
        // A two-frame confirmation has just one fresh interval. Discard
        // everything older, including positions retained across a loss.
        if (_seen == 1) first = _older;
        double span = Stopwatch.GetElapsedTime(first.At, at).TotalMilliseconds;
        _leadMs = Math.Min(p.MaxLeadMs, _leadFrames * span / Math.Min(_seen, 2) + Stopwatch.GetElapsedTime(at, now).TotalMilliseconds);
        double dx = p.X - _older.X, dy = p.Y - _older.Y;
        // After a reversal the previous direction would cancel the new velocity.
        if (dx * (_older.X - first.X) + dy * (_older.Y - first.Y) < 0)
        {
            first = _older;
            span = Stopwatch.GetElapsedTime(first.At, at).TotalMilliseconds;
        }
        double vx = Math.Clamp((p.X - first.X) / span, -4, 4);
        double vy = Math.Clamp((p.Y - first.Y) / span, -4, 4);
        return p with
        {
            FutureX = Math.Clamp(p.X + vx * _leadMs, 0, p.Width - 1),
            FutureY = Math.Clamp(p.Y + vy * _leadMs, 0, p.Height - 1)
        };
    }

    internal Output Update(ColorTrack.Estimate? observation, long at, long now, double originX, double originY)
    {
        lock (_gate)
        {
            if (observation is not { } point || TooLate(at, now) || Stale(at, now)) return Lose();
            if (_seen > 0 && at <= _last) return Lose();
            if (_seen > 0 && (point.Samples == 1 || Stale(_last, at))) Lose();
            if (_leadFrames > 0) point = Predict(point, at, now);
            _last = at;
            _seen = Math.Min(_seen + 1, confirmFrames);
            if (_seen < confirmFrames) return Set(new("confirming"));
            if (_recovering) { _recoveries++; _recovering = false; }
            _wasFollowing = true;
            int step = maxStepPx;
            if (_alignPx > 0 || Stages != null)
            {
                double ex = point.X - originX, ey = point.Y - originY;
                _errorPx = Math.Sqrt(ex * ex + ey * ey);
                if (_alignPx > 0) CheckAlignment(_errorPx <= _alignPx);
                if (Stages != null) step = Stages.Update(_errorPx, at);
            }
            double dx = point.FutureX - originX, dy = point.FutureY - originY;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance <= deadbandPx) return Set(new("following"));
            double gain = Math.Min(1, step / distance);
            return Set(new("following", dx * gain, dy * gain));
        }
    }

    internal void Expire(long now)
    {
        lock (_gate)
            if (_seen > 0 && Stale(_last, now)) Lose();
    }

    internal JsonObject Snapshot()
    {
        lock (_gate)
        {
            var current = _seen > 0 && Stale(_last, Stopwatch.GetTimestamp()) ? new Output("lost") : _output;
            var result = new JsonObject
            {
                ["state"] = current.State, ["dx"] = Math.Round(current.Dx, 3),
                ["dy"] = Math.Round(current.Dy, 3), ["recoveries"] = _recoveries
            };
            if (_objectId != 0) result["objectId"] = _objectId;
            if (Stages != null)
            {
                result["stage"] = current.State == "following" ? Stages.Number : 1;
                result["complete"] = current.State == "following" && Stages.Complete;
            }
            if ((_alignPx > 0 || Stages != null) && current.State == "following")
                result["errorPx"] = Math.Round(_errorPx, 3);
            if (_maxDecisionMs > 0) result["lateObservations"] = _lateObservations;
            if (_alignPx > 0)
            {
                result["aligned"] = current.State == "following" && _aligned;
            }
            if (_leadFrames > 0) result["effectiveLeadMs"] = current.State == "following" ? Math.Round(_leadMs, 3) : 0;
            if (Input != null) result["input"] = Input.Snapshot();
            return result;
        }
    }
}
