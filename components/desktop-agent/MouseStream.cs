namespace DesktopAgent;

/// <summary>
/// v1.7.2: `mouse-stream dx dy [--step n] [--interval-ms ms] [--button none|left|right|middle] [--pre-ms ms] [--post-ms ms]
/// [--no-coalesce]` presses a button (optional), streams relative MOUSEEVENTF_MOVE deltas of at most `step` counts per
/// event `interval-ms` apart, then releases the button -- all inside ONE action, so it can be a sequence/step step and
/// the button can never be left held between requests. For apps that read the mouse's movement itself (raw input /
/// DirectInput deltas, e.g. an orbit camera dragged with a held button) rather than the cursor position.
/// Pure logic only (no input is sent here), so it is unit-tested without a desktop (components/desktop-agent-tests).
/// </summary>
internal static class MouseStream
{
    public const int DefaultStep = 4;
    public const int DefaultIntervalMs = 8;
    public const int DefaultPreMs = 50;    // button held this long before the first delta (the app sees "held" first)
    public const int DefaultPostMs = 50;   // and this long after the last one before it is released
    public const int MaxStep = 10000;
    public const int MaxIntervalMs = 1000;
    public const int MaxHoldMs = 5000;
    public const int MaxEvents = 5000;
    public const int MaxTotalMs = 15000;
    public static readonly string[] Buttons = { "none", "left", "right", "middle" };

    /// <summary>Number of move events: the larger axis divided into parts of at most `step` counts (0 for no move).</summary>
    public static long EventCount(int dx, int dy, int step)
    {
        long m = Math.Max(Math.Abs((long)dx), Math.Abs((long)dy));
        return m == 0 ? 0 : (m + step - 1) / step;
    }

    /// <summary>Planned duration in ms: (events-1) x interval, plus pre/post holds when a button is pressed.</summary>
    public static long PlannedMs(int dx, int dy, int step, int intervalMs, string button, int preMs, int postMs)
    {
        long n = EventCount(dx, dy, step);
        long ms = n > 1 ? (n - 1) * intervalMs : 0;
        if (button != "none") ms += preMs + postMs;
        return ms;
    }

    /// <summary>Null when the options are usable, else the message for a BAD_ARGUMENT error.</summary>
    public static string? Validate(int dx, int dy, int step, int intervalMs, string button, int preMs, int postMs)
    {
        if (!Buttons.Contains(button)) return $"--button must be none|left|right|middle (got '{button}')";
        if (step < 1 || step > MaxStep) return $"--step must be 1..{MaxStep} counts per event (got {step})";
        if (intervalMs < 0 || intervalMs > MaxIntervalMs) return $"--interval-ms must be 0..{MaxIntervalMs} (got {intervalMs})";
        if (preMs < 0 || preMs > MaxHoldMs) return $"--pre-ms must be 0..{MaxHoldMs} (got {preMs})";
        if (postMs < 0 || postMs > MaxHoldMs) return $"--post-ms must be 0..{MaxHoldMs} (got {postMs})";
        long n = EventCount(dx, dy, step);
        if (n > MaxEvents) return $"dx/dy with --step {step} need {n} events; at most {MaxEvents} (raise --step)";
        if (n == 0 && button == "none") return "nothing to do: dx and dy are 0 and no --button";
        long total = PlannedMs(dx, dy, step, intervalMs, button, preMs, postMs);
        if (total > MaxTotalMs) return $"the stream would take {total} ms; at most {MaxTotalMs} ms (raise --step or lower --interval-ms)";
        return null;
    }

    /// <summary>The per-event deltas: they sum exactly to (dx, dy) and no event exceeds `step` on either axis.</summary>
    public static (int dx, int dy)[] Plan(int dx, int dy, int step)
    {
        long n = EventCount(dx, dy, step);
        return n == 0 ? Array.Empty<(int, int)>() : RelMove.Split(dx, dy, (int)n);
    }
}
