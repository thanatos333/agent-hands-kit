using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;

namespace DesktopAgent;

internal interface IColorCounter
{
    void Prefetch(int[] rect) { }
    double ColorScore(int[] rect, string color, int tolerance);
}

internal interface IColorTracker : IColorCounter
{
    // Null score requests a complete CPU pass. A null blob alone is valid.
    double? TrackScore(int[] rect, string color, int tolerance, out ColorTrack.Blob? blob, BlobSet? objects = null);
}

internal interface IDeadlineTracker : IColorTracker
{
    // False skips this observation. True with a null score means point overflow.
    bool TryTrack(int[] rect, string color, int tolerance, long deadline, out double? score,
        out ColorTrack.Blob? blob, BlobSet? objects);
}

// One instance per eligible shadow watch. Time the first method on each frame,
// including CPU readback. Revalidate the first GPU result each sampling round.
internal sealed class AutoColor
{
    private const int Samples = 9;
    private readonly long[] _cpu = new long[Samples], _gpu = new long[Samples];
    private int _index, _remaining, _late;
    private int _misses;
    private bool _preferGpu;
    private volatile string _mode = "sampling";
    private volatile string? _error;
    private BlobSet? _reference;
    private bool _verificationPending;
    internal long CpuScores, GpuScores, Checks, Avoided, Overflows;
    private long _timeouts, _momentHits, _momentFallbacks;

    internal bool UseGpu => _error == null && (_remaining > 0 ? _preferGpu : _index % 2 == 1);

    internal void Record(long ticks, bool timeout = false)
    {
        if (_error != null) return;
        if (timeout) _misses++;
        if (_remaining == 0)
        {
            (UseGpu ? _gpu : _cpu)[_index / 2] = ticks;
            if (++_index < Samples * 2) return;
            Array.Sort(_cpu);
            Array.Sort(_gpu);
            // A discarded sample has no useful latency. Do not let a quick
            // timeout beat a slower CPU result when the GPU is unreliable.
            _preferGpu = _misses < 2 && _gpu[Samples/2] < _cpu[Samples/2] * 0.9;
            _mode = _preferGpu ? "gpu" : "cpu";
            _remaining = 300;
            _late = _misses = 0;
        }
        else
        {
            if (_preferGpu && _misses >= 2)
            {
                _preferGpu = false;
                _mode = "cpu";
                _remaining = 30;
                _late = _misses = 0;
                return;
            }
            if (_remaining % 30 == 1) _misses = 0;
            _late = ticks > Stopwatch.Frequency / 200 ? _late + 1 : 0;
            if (--_remaining == 0 || _late >= 3)
            {
                _index = _remaining = _misses = 0;
                _mode = "sampling";
            }
        }
    }

    internal double Score(IColorCounter gpu, WatchOps.Detector d, int[] rect, ReflexTick frame,
        bool alreadyOver, out Bitmap? crop) =>
        Score(gpu, d, rect, frame, alreadyOver, false, out crop, out _);

    internal double Score(IColorCounter gpu, WatchOps.Detector d, int[] rect, ReflexTick frame,
        bool alreadyOver, bool track, out Bitmap? crop, out ColorTrack.Blob? blob, BlobSet? objects = null)
        => ScoreUntil(gpu, d, rect, frame, alreadyOver, track, out crop, out blob, objects, 0)!.Value;

    internal double? ScoreUntil(IColorCounter gpu, WatchOps.Detector d, int[] rect, ReflexTick frame,
        bool alreadyOver, bool track, out Bitmap? crop, out ColorTrack.Blob? blob, BlobSet? objects, long deadline)
    {
        crop = null;
        blob = null;
        bool useGpu = UseGpu;
        // An overflowing sample has no GPU candidates to validate.
        if (_remaining == 0 && _index == 1) _verificationPending = true;
        long start = Stopwatch.GetTimestamp();
        if (useGpu)
        {
            double? value;
            try
            {
                // Only known, mandatory checks need a copy before the score.
                if (_verificationPending && !frame.Contains(rect) &&
                    (deadline == 0 || start < deadline)) gpu.Prefetch(rect);
                if (track)
                {
                    if (gpu is not IColorTracker tracker) throw new NotSupportedException();
                    var capture = gpu as DxgiCapture;
                    long summaries = capture?.MomentHits ?? 0, fallbacks = capture?.MomentFallbacks ?? 0;
                    if (deadline == 0) value = tracker.TrackScore(rect, d.Color!, d.Tol, out blob, objects);
                    else
                    {
                        if (tracker is not IDeadlineTracker timed) throw new NotSupportedException();
                        if (!timed.TryTrack(rect, d.Color!, d.Tol, deadline, out value, out blob, objects))
                        {
                            Interlocked.Increment(ref _timeouts);
                            Record(Math.Max(Stopwatch.Frequency / 200 + 1, Stopwatch.GetTimestamp() - start), timeout: true);
                            _verificationPending = true;
                            objects?.Clear();
                            blob = null;
                            return null;
                        }
                    }
                    if (capture != null)
                    {
                        Interlocked.Add(ref _momentHits, capture.MomentHits - summaries);
                        Interlocked.Add(ref _momentFallbacks, capture.MomentFallbacks - fallbacks);
                    }
                }
                else value = gpu.ColorScore(rect, d.Color!, d.Tol);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or
                EntryPointNotFoundException or InvalidOperationException or ArgumentException or NotSupportedException
                or NotImplementedException or UnauthorizedAccessException)
            {
                Disable(ex.GetType().Name + " 0x" + ex.HResult.ToString("X8"));
                return Cpu(d, rect, frame, track, out crop, out blob, objects);
            }
            Interlocked.Increment(ref GpuScores);
            if (value == null)
            {
                Interlocked.Increment(ref Overflows);
                double fallback = Cpu(d, rect, frame, track, out crop, out blob, objects);
                Record(Stopwatch.GetTimestamp() - start);
                return fallback;
            }
            Record(Stopwatch.GetTimestamp() - start);
            // Any possible edge needs a real crop for review. Verify that exact frame.
            if (_verificationPending || (!alreadyOver && d.Threshold is double t && value >= t))
            {
                var gpuBlob = blob;
                var components = objects == null ? null : (_reference ??= new BlobSet());
                double reference = Cpu(d, rect, frame, track, out crop, out blob, components);
                Interlocked.Increment(ref Checks);
                _verificationPending = false;
                if (value != reference) Disable("pixel count mismatch");
                else if (gpuBlob != blob || (objects != null && !objects.SameAs(components!)))
                    Disable("component mismatch");
                components?.CopyTo(objects!);
                return reference;
            }
            Interlocked.Increment(ref Avoided);
            return value.Value;
        }
        double result = Cpu(d, rect, frame, track, out crop, out blob, objects);
        Record(Stopwatch.GetTimestamp() - start);
        return result;
    }

    private double Cpu(WatchOps.Detector d, int[] rect, ReflexTick frame, bool track,
        out Bitmap crop, out ColorTrack.Blob? blob, BlobSet? objects)
    {
        crop = frame.Get(rect);
        Interlocked.Increment(ref CpuScores);
        return WatchOps.Score(d, crop, track, out blob, objects);
    }

    private void Disable(string error)
    {
        _error = error;
        _mode = "cpu";
    }

    internal JsonObject Status() => new()
    {
        ["mode"] = _mode, ["error"] = _error,
        ["momentHits"] = Interlocked.Read(ref _momentHits),
        ["momentFallbacks"] = Interlocked.Read(ref _momentFallbacks),
        ["pointOverflows"] = Interlocked.Read(ref Overflows),
        ["gpuTimeouts"] = Interlocked.Read(ref _timeouts),
        ["cpuScores"] = Interlocked.Read(ref CpuScores), ["gpuScores"] = Interlocked.Read(ref GpuScores),
        ["checks"] = Interlocked.Read(ref Checks), ["avoidedCrops"] = Interlocked.Read(ref Avoided)
    };
}
