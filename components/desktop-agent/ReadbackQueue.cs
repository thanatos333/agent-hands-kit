using System.Diagnostics;
using System.Drawing;

namespace DesktopAgent;

internal interface IReadback
{
    void Submit(int index, Rectangle rect);
    bool Ready(int index, uint waitMs);
    Bitmap? Read(int index, Rectangle rect);
}

// Single-owner queue. Only a completed slot can be reused, even after a move.
internal sealed class ReadbackQueue
{
    private readonly long[] _pending = new long[3];
    private Rectangle _region;
    private long _discardThrough;
    internal long Dropped, Delivered, Full, Deferred;
    internal bool Pending => _pending[0] != 0 || _pending[1] != 0 || _pending[2] != 0;

    internal void Invalidate()
    {
        foreach (long at in _pending) _discardThrough = Math.Max(_discardThrough, at);
    }

    internal void Reset()
    {
        Array.Clear(_pending);
        _discardThrough = 0;
        _region = default;
    }

    internal Bitmap? Pump(IReadback gpu, Rectangle region, long acquired, out long captured,
        Func<long>? clock = null)
    {
        long Now() => clock?.Invoke() ?? Stopwatch.GetTimestamp();
        if (region != _region) { Invalidate(); _region = region; }
        long now = Now();
        int newest = -1;
        captured = 0;
        for (int i = 0; i < _pending.Length; ++i)
        {
            long at = _pending[i];
            if (at == 0) continue;
            double age = Stopwatch.GetElapsedTime(at, now).TotalMilliseconds;
            if (!gpu.Ready(i, 0))
            {
                if (age >= 250) throw new TimeoutException("GPU readback stalled");
                continue;
            }
            _pending[i] = 0;
            if (at <= _discardThrough || at <= captured || age >= 16)
            {
                Interlocked.Increment(ref Dropped);
                continue;
            }
            if (newest >= 0) Interlocked.Increment(ref Dropped);
            newest = i;
            captured = at;
        }

        // Reserve the selected slot until its pixels have been copied.
        int free = -1;
        for (int i = 0; i < _pending.Length; i++)
            if (i != newest && _pending[i] == 0) { free = i; break; }
        if (acquired != 0 && free >= 0)
        {
            bool single = newest < 0 && !Pending;
            gpu.Submit(free, region);
            _pending[free] = acquired;
            // Wake on fast transfers without waiting for another desktop update.
            if (single && gpu.Ready(free, 1))
            {
                newest = free;
                captured = acquired;
                _pending[free] = 0;
            }
        }
        Bitmap? image = null;
        if (newest >= 0)
        {
            image = gpu.Read(newest, region);
            if (image == null)
            {
                // Completion notification can precede a successful nonblocking Map.
                // Keep the slot reserved and try again on the next tick.
                _pending[newest] = captured;
                Interlocked.Increment(ref Deferred);
                if (acquired != 0 && free < 0) Interlocked.Increment(ref Full);
                return null;
            }
            _discardThrough = captured;
            if (Stopwatch.GetElapsedTime(captured, Now()).TotalMilliseconds >= 16)
            {
                image.Dispose();
                image = null;
                Interlocked.Increment(ref Dropped);
            }
            else Interlocked.Increment(ref Delivered);
        }
        if (acquired != 0 && free < 0)
        {
            if (newest < 0) Interlocked.Increment(ref Full);
            else
            {
                try { gpu.Submit(newest, region); _pending[newest] = acquired; }
                catch { image?.Dispose(); throw; }
            }
        }
        return image;
    }
}
