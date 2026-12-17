using System.Text.Json.Nodes;

namespace DesktopAgent;

// Turns a follow correction (pixels) into relative mouse counts for an acting
// (non-shadow) watch. Pure arithmetic; the watch hands the counts to the plan
// scheduler, which sends them in order and drops a correction superseded before
// it was sent. Fractions carry over between frames and reset on loss.
internal sealed class FollowInput(double gain, int maxCounts)
{
    internal double Gain => gain;
    internal int MaxCounts => maxCounts;
    private double _restX, _restY;
    internal long Corrections, TotalDx, TotalDy, Sent, Superseded, Blocked;
    private volatile string? _lastBlock;

    internal static FollowInput Parse(JsonNode? node)
    {
        if (node is not JsonObject config)
            throw new AgentError("BAD_ARGUMENT", "follow.input must be an object {\"gain\":g,\"maxCounts\":n}");
        foreach (var field in config)
            if (field.Key is not ("gain" or "maxCounts"))
                throw new AgentError("BAD_ARGUMENT", $"unknown follow.input option '{field.Key}'");
        if (config["gain"] is not JsonValue g || !g.TryGetValue<double>(out double value) ||
            !double.IsFinite(value) || value <= 0 || value > 8)
            throw new AgentError("BAD_ARGUMENT", "follow.input.gain (mouse counts per pixel) is required, 0 < gain <= 8");
        int max = 64;
        if (config.ContainsKey("maxCounts") &&
            (config["maxCounts"] is not JsonValue m || !m.TryGetValue<int>(out max) || max is < 1 or > 1024))
            throw new AgentError("BAD_ARGUMENT", "follow.input.maxCounts must be an integer 1..1024");
        return new FollowInput(value, max);
    }

    /// <summary>Counts to send for one controller output, or null when nothing moves.</summary>
    internal (int Dx, int Dy)? Next(FollowProgram.Output output)
    {
        if (output.State != "following")
        {
            _restX = _restY = 0;
            return null;
        }
        if (output.Dx == 0 && output.Dy == 0) return null;
        double x = output.Dx * gain + _restX, y = output.Dy * gain + _restY;
        int dx = (int)Math.Clamp(Math.Round(x, MidpointRounding.AwayFromZero), -maxCounts, maxCounts);
        int dy = (int)Math.Clamp(Math.Round(y, MidpointRounding.AwayFromZero), -maxCounts, maxCounts);
        // Never carry more than one count: a clamped step must not wind up.
        _restX = Math.Clamp(x - dx, -1, 1);
        _restY = Math.Clamp(y - dy, -1, 1);
        if (dx == 0 && dy == 0) return null;
        Interlocked.Increment(ref Corrections);
        Interlocked.Add(ref TotalDx, dx);
        Interlocked.Add(ref TotalDy, dy);
        return (dx, dy);
    }

    /// <summary>Called by the scheduler for every correction it was given: null = sent.</summary>
    internal void Done(string? reason)
    {
        if (reason == null) Interlocked.Increment(ref Sent);
        else if (reason == PlanScheduler.Superseded) Interlocked.Increment(ref Superseded);
        else { Interlocked.Increment(ref Blocked); _lastBlock = reason; }
    }

    internal JsonObject Snapshot() => new()
    {
        ["gain"] = gain, ["maxCounts"] = maxCounts, ["corrections"] = Interlocked.Read(ref Corrections),
        ["totalDx"] = Interlocked.Read(ref TotalDx), ["totalDy"] = Interlocked.Read(ref TotalDy),
        ["sent"] = Interlocked.Read(ref Sent), ["superseded"] = Interlocked.Read(ref Superseded),
        ["blocked"] = Interlocked.Read(ref Blocked), ["lastBlock"] = _lastBlock
    };
}
