namespace DesktopAgent;

/// <summary>
/// v1.7.1: `move dx dy --rel --steps n [--interval-ms ms]` splits one relative mouse move into n smaller moves sent
/// a short interval apart. Games that read raw mouse deltas (camera look) turn by an uneven amount when one large
/// delta arrives at once; n small ones give a smooth, repeatable turn. Pure logic only (no input is sent here),
/// so it is unit-tested without a desktop (components/desktop-agent-tests).
/// </summary>
internal static class RelMove
{
    public const int MaxSteps = 1000;
    public const int MaxIntervalMs = 1000;
    public const int MaxTotalMs = 10000;
    public const int DefaultIntervalMs = 10;

    /// <summary>The n parts of (dx, dy). They sum exactly to (dx, dy); each part differs from dx/n, dy/n by less
    /// than 1; a negative move is the mirror of the positive one.</summary>
    public static (int dx, int dy)[] Split(int dx, int dy, int steps)
    {
        if (steps < 1) throw new ArgumentOutOfRangeException(nameof(steps), "steps must be at least 1");
        var parts = new (int dx, int dy)[steps];
        long px = 0, py = 0;
        for (int i = 1; i <= steps; i++)
        {
            long tx = RoundDiv((long)dx * i, steps), ty = RoundDiv((long)dy * i, steps);
            parts[i - 1] = ((int)(tx - px), (int)(ty - py));
            px = tx; py = ty;
        }
        return parts;
    }

    /// <summary>Null when the options are usable, else the message for a BAD_ARGUMENT error.</summary>
    public static string? Validate(int steps, int intervalMs)
    {
        if (steps < 1 || steps > MaxSteps) return $"--steps must be 1..{MaxSteps} (got {steps})";
        if (intervalMs < 0 || intervalMs > MaxIntervalMs) return $"--interval-ms must be 0..{MaxIntervalMs} (got {intervalMs})";
        long total = (long)(steps - 1) * intervalMs;
        if (total > MaxTotalMs) return $"--steps x --interval-ms would take {total} ms; at most {MaxTotalMs} ms per move";
        return null;
    }

    // Rounds half away from zero, so Split(-dx) mirrors Split(dx).
    private static long RoundDiv(long a, long b)
    {
        long q = Math.DivRem(Math.Abs(a), b, out long r);
        if (2 * r >= b) q++;
        return a < 0 ? -q : q;
    }
}
