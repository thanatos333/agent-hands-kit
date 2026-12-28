using System.Drawing;

namespace DesktopAgent;

internal interface IDesktopFrame : IDisposable
{
    Rectangle Bounds { get; }
    bool Acquire(uint waitMs);
    Bitmap Copy(int x, int y, int width, int height);
    void Release();
}

// Owned by the watcher thread. A missing backend or lost duplication session
// must never stop monitoring. Back off before reopening a failed device.
internal sealed class ShadowCapture(Func<IDesktopFrame> open, Func<int, int, int, int, Bitmap> gdi,
    Func<long>? clock = null) : IDisposable
{
    private long Now => clock?.Invoke() ?? Environment.TickCount64;
    private IDesktopFrame? _device;
    internal IColorCounter? Counter => _stream == null && _ready ? _device as IColorCounter : null;
    private long _retryAt, _refreshAt;
    private bool _ready, _unchanged;
    internal readonly ReadbackQueue Queue = new();
    private object? _stream;
    private Bitmap? _completed;
    internal long AcquiredAt { get; private set; }
    internal bool Owns(int[] r) => _ready && _device != null &&
        _device.Bounds.Contains(new Rectangle(r[0], r[1], r[2], r[3]));
    internal long Frames, Fallbacks, Errors, Skipped;
    internal string? LastError;

    // A live duplication session can block on the next update instead of sleeping.
    // Yield on bursts of cursor notifications, and keep normal pacing during backoff.
    internal int Delay(int interval, double previousMs, bool periodic, bool events) =>
        events && _device != null ? (previousMs < 1 ? 1 : 0)
                                  : ReflexTick.Delay(interval, previousMs, periodic);

    internal void Begin(bool edgeOnly = true, bool events = false, object? stream = null)
    {
        if (!ReferenceEquals(_stream, stream))
        {
            Queue.Invalidate();
            _stream = stream;
        }
        _unchanged = false;
        if (Now < _retryAt) return;
        try
        {
            _device ??= open();
            bool draining = stream != null && Queue.Pending;
            _ready = _device.Acquire(events && edgeOnly && !draining ? 8u : 1u);
            AcquiredAt = _ready ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (_ready) Interlocked.Increment(ref Frames);
            // A level-triggered watch may need to refire on a static screen.
            // Edge watches still refresh periodically for changed anchors/configuration.
            long now = Now;
            _unchanged = edgeOnly && !_ready && now < _refreshAt;
            if (!_unchanged) _refreshAt = now + 100;
        }
        catch (Exception e) { Fail(e); }
    }

    private object? _priorWatch;
    private Rectangle _priorRect;
    private long _priorAt;
    internal long CleanRegions;
    internal bool Clean(object watch, int[] r)
    {
        var rect = new Rectangle(r[0], r[1], r[2], r[3]);
        if (ReferenceEquals(watch, _priorWatch) && rect == _priorRect && Now - _priorAt < 100 &&
            Owns(r) && _device is DxgiCapture capture && capture.Unchanged(r))
        {
            Interlocked.Increment(ref CleanRegions);
            Interlocked.Increment(ref Skipped);
            return true;
        }
        return false;
    }
    internal void Scored(object watch, int[] r)
    {
        _priorWatch = watch;
        _priorRect = new Rectangle(r[0], r[1], r[2], r[3]);
        _priorAt = Now;
    }
    internal void InvalidateRegion() => _priorWatch = null;

    internal bool ShouldScore(int[] r)
    {
        if (_stream != null && _device is IReadback gpu)
        {
            var region = new Rectangle(r[0], r[1], r[2], r[3]);
            if (!_device.Bounds.Contains(region)) Queue.Invalidate();
            else
            {
                try
                {
                    _completed = Queue.Pump(gpu, region, AcquiredAt, out long at);
                    if (_completed != null)
                    {
                        AcquiredAt = at;
                        _ready = true;
                        return true;
                    }
                    if (_ready || Queue.Pending || _unchanged)
                    {
                        Interlocked.Increment(ref Skipped);
                        return false;
                    }
                }
                catch (Exception e) { Fail(e); }
            }
        }
        if (!_unchanged || _device == null ||
            !_device.Bounds.Contains(new Rectangle(r[0], r[1], r[2], r[3]))) return true;
        Interlocked.Increment(ref Skipped);
        return false;
    }

    internal Bitmap Capture(int x, int y, int width, int height)
    {
        if (_completed != null)
        {
            var result = _completed;
            _completed = null;
            return result;
        }
        if (_ready)
        {
            try { return _device!.Copy(x, y, width, height); }
            catch (ArgumentException) { } // partly or entirely outside the primary output
            catch (Exception e) { Fail(e); }
        }
        Interlocked.Increment(ref Fallbacks);
        return gdi(x, y, width, height);
    }

    private void Fail(Exception e)
    {
        LastError = $"{e.GetType().Name} 0x{e.HResult:X8}";
        Interlocked.Increment(ref Errors);
        Dispose();
        _retryAt = Now + 5000;
    }

    internal void End()
    {
        _completed?.Dispose();
        _completed = null;
        _ready = false;
        AcquiredAt = 0;
        _device?.Release();
    }

    public void Dispose()
    {
        _completed?.Dispose();
        _completed = null;
        Queue.Reset();
        _stream = null;
        _ready = false;
        AcquiredAt = 0;
        _device?.Dispose();
        _device = null;
        _refreshAt = 0;
        InvalidateRegion();
    }
}
