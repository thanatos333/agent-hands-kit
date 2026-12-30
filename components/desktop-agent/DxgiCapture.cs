using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopAgent;

// Thread-confined. Call Release even for a cursor-only update or a failed texture query.
internal sealed class DxgiCapture : IDesktopFrame, IReadback, IDeadlineTracker
{
    private const string Library = "ahk_dxgi.dll";
    private nint _session;
    private uint[]? _points;
    private bool _useMoments = WatchOps.VisionFlag("AHK_WATCH_GPU_MOMENTS");
    internal long MomentHits, MomentFallbacks;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern unsafe int ahkMoments(nint session, int x, int y, int w, int h,
        int rgb, int tolerance, uint* output, int length, long deadline);
    public Rectangle Bounds { get; } = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkOpen(out nint session);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkColor(nint session, int x, int y, int w, int h,
        int rgb, int tolerance, out uint hits);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern unsafe int ahkTrack(nint session, int x, int y, int w, int h,
        int rgb, int tolerance, uint* output, int length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern unsafe int ahkTrackUntil(nint session, int x, int y, int w, int h,
        int rgb, int tolerance, uint* output, int length, long deadline);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkAcquire(nint session, uint waitMs);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkPrepareTrack(nint session);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkFrameTiming(nint session, out long present, out uint accumulated);

        /// <summary>Why the last Acquire returned false: a timeout, a cursor-only update or protected content.</summary>
        internal enum AcquireKind { Frame = 0, Timeout = 1, PointerOnly = 2, Protected = 3, Error = -1 }

        internal AcquireKind LastAcquire()
        {
            ObjectDisposedException.ThrowIf(_session == 0, this);
            Marshal.ThrowExceptionForHR(ahkAcquireKind(_session, out int kind));
            return (AcquireKind)kind;
        }
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [DllImport(Library)] private static extern int ahkAcquireKind(nint session, out int kind);

        internal (long Present, uint Accumulated) FrameTiming()
        {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        Marshal.ThrowExceptionForHR(ahkFrameTiming(_session, out long present, out uint accumulated));
        return (present, accumulated);
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkCopy(nint session, int x, int y, int w, int h, nint data, int stride);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkPrefetch(nint session, int x, int y, int w, int h);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkUnchanged(nint session, int x, int y, int w, int h);
    private bool _legacyMetadata;
    internal bool Unchanged(int[] r)
    {
        if (_session == 0 || _legacyMetadata) return false;
        try { return ahkUnchanged(_session, r[0], r[1], r[2], r[3]) == 0; }
        catch (EntryPointNotFoundException) { _legacyMetadata = true; return false; }
    }

    private bool _legacyCopy;
    public void Prefetch(int[] rect)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        if (_legacyCopy) return;
        try { Marshal.ThrowExceptionForHR(ahkPrefetch(_session, rect[0], rect[1], rect[2], rect[3])); }
        catch (EntryPointNotFoundException) { _legacyCopy = true; }
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern void ahkRelease(nint session);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern void ahkClose(nint session);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkSubmit(nint session, int index, int x, int y, int w, int h);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkPoll(nint session, int index, uint waitMs);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport(Library)] private static extern int ahkRead(nint session, int index, int w, int h, nint data, int stride);

    private int _prepareResult;
    internal DxgiCapture(bool prepareTracking = false)
    {
        Marshal.ThrowExceptionForHR(ahkOpen(out _session));
        if (prepareTracking) PrepareTracking();
    }

    internal bool PrepareTracking()
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        try { _prepareResult = ahkPrepareTrack(_session); }
        catch (EntryPointNotFoundException) { return false; } // older DLL uses lazy creation
        return _prepareResult == 0;
    }

    public double ColorScore(int[] r, string color, int tolerance)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        var (red, green, blue) = DesktopOps.ParseHex(color);
        Marshal.ThrowExceptionForHR(ahkColor(_session, r[0], r[1], r[2], r[3],
            (red << 16) | (green << 8) | blue, tolerance, out uint hits));
        if (hits > (long)r[2] * r[3]) throw new InvalidOperationException("Invalid GPU pixel count");
        return hits / ((double)r[2] * r[3]);
    }

    public double? TrackScore(int[] r, string color, int tolerance, out ColorTrack.Blob? blob,
        BlobSet? objects = null)
    {
        TryTrack(r, color, tolerance, 0, out var score, out blob, objects);
        return score;
    }

    public unsafe bool TryTrack(int[] r, string color, int tolerance, long deadline, out double? score,
        out ColorTrack.Blob? blob, BlobSet? objects)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        Marshal.ThrowExceptionForHR(_prepareResult);
        var (red, green, blue) = DesktopOps.ParseHex(color);
        var output = _points ??= new uint[4097];
        score = null;
        blob = null;
        objects?.Clear();
        int rgb = (red << 16) | (green << 8) | blue;
        if (_useMoments && objects == null)
        {
            uint* m = stackalloc uint[4];
            try
            {
                int hr = ahkMoments(_session, r[0], r[1], r[2], r[3], rgb, tolerance, m, 4, deadline);
                Marshal.ThrowExceptionForHR(hr);
                if (hr != 0) return false;
                long n = m[0];
                if (n > (long)r[2] * r[3]) throw new InvalidOperationException("Invalid GPU area");
                // No disconnected mask can have a single root. Ambiguous
                // shapes and possible uint wraps require the exact old route.
                if (n < 4 || (m[3] == 1 && n * (Math.Max(r[2], r[3]) - 1) <= uint.MaxValue &&
                    m[1] <= n * (r[2] - 1) && m[2] <= n * (r[3] - 1)))
                {
                    if (n >= 4) blob = new ColorTrack.Blob((double)m[1] / n, (double)m[2] / n, (int)n);
                    score = n / ((double)r[2] * r[3]);
                    MomentHits++;
                    return true;
                }
            }
            catch (EntryPointNotFoundException) { _useMoments = false; }
            MomentFallbacks++;
        }
        fixed (uint* ptr = output)
        {
            int hr = deadline == 0
                ? ahkTrack(_session, r[0], r[1], r[2], r[3], rgb, tolerance, ptr, output.Length)
                : ahkTrackUntil(_session, r[0], r[1], r[2], r[3], rgb, tolerance, ptr, output.Length, deadline);
            Marshal.ThrowExceptionForHR(hr);
            if (hr != 0) return false;
        }
        if (output[0] > (long)r[2] * r[3]) throw new InvalidOperationException("Invalid GPU point count");
        if (output[0] >= output.Length) return true;
        blob = ColorTrack.Locate(output.AsSpan(1, (int)output[0]), r[2], r[3], objects);
        score = output[0] / ((double)r[2] * r[3]);
        return true;
    }

    public bool Acquire(uint waitMs)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        int hr = ahkAcquire(_session, waitMs);
        Marshal.ThrowExceptionForHR(hr);
        return hr == 0;
    }

    public void Submit(int index, Rectangle rect)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        Marshal.ThrowExceptionForHR(ahkSubmit(_session, index, rect.X, rect.Y, rect.Width, rect.Height));
    }

    public bool Ready(int index, uint waitMs)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        int hr = ahkPoll(_session, index, waitMs);
        Marshal.ThrowExceptionForHR(hr);
        return hr == 0;
    }

    public Bitmap? Read(int index, Rectangle rect)
    {
        try { return CopyPixels(rect.X, rect.Y, rect.Width, rect.Height, index); }
        catch (COMException e) when ((uint)e.HResult == 0x887A000A) { return null; } // WAS_STILL_DRAWING
    }
    public Bitmap Copy(int x, int y, int width, int height) => CopyPixels(x, y, width, height, -1);

    private Bitmap CopyPixels(int x, int y, int width, int height, int index)
    {
        ObjectDisposedException.ThrowIf(_session == 0, this);
        var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            var data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, image.PixelFormat);
            try
            {
                Marshal.ThrowExceptionForHR(index < 0
                    ? ahkCopy(_session, x, y, width, height, data.Scan0, data.Stride)
                    : ahkRead(_session, index, width, height, data.Scan0, data.Stride));
            }
            finally { image.UnlockBits(data); }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    public void Release()
    {
        if (_session != 0) ahkRelease(_session);
    }

    public void Dispose()
    {
        if (_session != 0) ahkClose(_session);
        _session = 0;
    }
}
