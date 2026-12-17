namespace DesktopAgent;

// Only shadow observers participate. Exclude blocking frame acquisition
// and require sustained pressure before backing off.
internal sealed class ShadowPacing
{
    private int high, low, period;
    internal int ExtraMs { get; private set; }

    internal int Update(int requested, double workMs, bool enabled)
    {
        if (!enabled || requested != period)
        {
            period = requested;
            high = low = ExtraMs = 0;
        }
        if (!enabled) return 0;
        double effective = requested + ExtraMs;
        high = workMs > effective * 0.8 ? high + 1 : 0;
        low = workMs < effective * 0.5 ? low + 1 : 0;
        if (high >= 4)
        {
            ExtraMs = Math.Min(Math.Min(requested * 2, 32), ExtraMs + Math.Max(1, requested / 2));
            high = 0;
        }
        if (low >= 16)
        {
            ExtraMs = Math.Max(0, ExtraMs - Math.Max(1, requested / 4));
            low = 0;
        }
        return ExtraMs;
    }
}
