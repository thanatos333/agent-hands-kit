using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopAgent;

/// <summary>Speed-adopt item 1: the guarded DXGI screenshot route. One worker
/// thread owns its own duplication session (D3D calls stay on that thread).
/// For each request it acquires the newest frame (no wait by default), checks
/// it with FreshGuard and an independent GDI cross-probe, and returns the DXGI
/// pixels only when all checks pass; otherwise it captures with GDI (BitBlt)
/// and says why. The route never reuses an earlier image.</summary>
internal static class GuardedCapture
{
    internal sealed record Outcome(Bitmap Image, JsonInfo Info);
    internal sealed record JsonInfo(string Route, string? Reason, long RequestQpc, long PresentQpc, long PreviousPresentQpc,
        uint Accumulated, long AcquireReturnQpc, int ProbeChecked, int ProbeMismatch, double DxgiMs, double TotalMs);

    private sealed class Job
    {
        public required Rectangle Rect;
        public required bool AfterChange;
        public required uint WaitMs;
        public readonly TaskCompletionSource<Outcome> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly BlockingCollection<Job> Queue = new();
    private static Thread? _worker;
    private static readonly object StartGate = new();
    private static DxgiCapture? _session;
    private static long _lastPresent;
    private static readonly Dictionary<Rectangle, string> LastHash = new();

    internal const int ProbeTolerance = 3;

    internal static Outcome Capture(int x, int y, int w, int h, bool afterChange, uint waitMs = 0)
    {
        lock (StartGate)
        {
            if (_worker == null)
            {
                _worker = new Thread(Run) { IsBackground = true, Name = "dxgi-guarded" };
                _worker.Start();
            }
        }
        var job = new Job { Rect = new Rectangle(x, y, w, h), AfterChange = afterChange, WaitMs = Math.Min(waitMs, 200) };
        Queue.Add(job);
        if (!job.Done.Task.Wait(5000))
        {
            // The worker is stuck (driver hang): never block the caller on it.
            var gdi = DesktopOps.CaptureBitmap(x, y, w, h);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            return new Outcome(gdi, new JsonInfo("gdi-fallback", "worker-timeout", now, 0, 0, 0, 0, 0, 0, 0, 0));
        }
        return job.Done.Task.Result;
    }

    private static void Run()
    {
        foreach (var job in Queue.GetConsumingEnumerable())
        {
            try { job.Done.TrySetResult(Serve(job)); }
            catch (Exception ex)
            {
                try
                {
                    var r = job.Rect;
                    var gdi = DesktopOps.CaptureBitmap(r.X, r.Y, r.Width, r.Height);
                    job.Done.TrySetResult(new Outcome(gdi, new JsonInfo("gdi-fallback", "error:" + ex.GetType().Name,
                        System.Diagnostics.Stopwatch.GetTimestamp(), 0, 0, 0, 0, 0, 0, 0, 0)));
                }
                catch (Exception inner) { job.Done.TrySetException(inner); }
            }
        }
    }

    private static double Ms(long from, long to) => (to - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    private static Outcome Serve(Job job)
    {
        long requestQpc = System.Diagnostics.Stopwatch.GetTimestamp();
        var r = job.Rect;
        Bitmap? dxgi = null;
        string? acquireNote = null;
        bool acquired = false;
        uint accumulated = 0;
        long present = 0, acquireReturn = 0;
        long previous = _lastPresent;
        bool inside = false, black = false, probeBlack = false, sameHash = false;
        int checkedPx = 0, mismatch = 0;
        double dxgiMs = 0;
        try
        {
            _session ??= new DxgiCapture();
            var b = _session.Bounds;
            inside = r.X >= b.X && r.Y >= b.Y && r.Right <= b.Right && r.Bottom <= b.Bottom && r.Width > 0 && r.Height > 0;
            if (inside)
            {
                bool got = _session.Acquire(job.WaitMs);
                acquireReturn = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!got)
                {
                    var kind = SafeKind();
                    acquireNote = kind switch
                    {
                        DxgiCapture.AcquireKind.Timeout => "no-new-frame",
                        DxgiCapture.AcquireKind.PointerOnly => "cursor-only-update",
                        DxgiCapture.AcquireKind.Protected => "protected-content",
                        _ => "acquire-failed",
                    };
                    _session.Release();
                }
                else
                {
                    try
                    {
                        acquired = true;
                        (present, accumulated) = _session.FrameTiming();
                        dxgi = _session.Copy(r.X - b.X, r.Y - b.Y, r.Width, r.Height);
                    }
                    finally { _session.Release(); }
                    if (present > _lastPresent) _lastPresent = present;
                }
                dxgiMs = Ms(requestQpc, System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }
        catch (Exception ex)
        {
            acquireNote = "dxgi-error:" + (ex is COMException ce ? $"0x{ce.HResult:X8}" : ex.GetType().Name);
            dxgi?.Dispose(); dxgi = null; acquired = false;
            try { _session?.Dispose(); } catch { }
            _session = null; // reopen on the next request (access lost, mode change, ...)
        }

        if (dxgi != null)
        {
            var (rows, cols) = FreshGuard.ProbeLines(r.Width, r.Height);
            (checkedPx, mismatch, black, probeBlack) = CrossProbe(dxgi, r, rows, cols);
            string hash = Hash(dxgi);
            lock (LastHash) sameHash = LastHash.TryGetValue(r, out var h) && h == hash;
            var facts0 = new FreshGuard.Facts(true, null, accumulated, present, previous, inside, black, probeBlack,
                job.AfterChange, sameHash, checkedPx, mismatch);
            if (FreshGuard.Reject(facts0) == null)
            {
                lock (LastHash) { LastHash[r] = hash; if (LastHash.Count > 64) LastHash.Clear(); }
                long done = System.Diagnostics.Stopwatch.GetTimestamp();
                return new Outcome(dxgi, new JsonInfo("dxgi", null, requestQpc, present, previous, accumulated, acquireReturn,
                    checkedPx, mismatch, dxgiMs, Ms(requestQpc, done)));
            }
        }
        var facts = new FreshGuard.Facts(acquired, acquireNote, accumulated, present, previous, inside, black, probeBlack,
            job.AfterChange, sameHash, checkedPx, mismatch);
        string reason = FreshGuard.Reject(facts) ?? "unknown";
        dxgi?.Dispose();
        var gdi = DesktopOps.CaptureBitmap(r.X, r.Y, r.Width, r.Height);
        lock (LastHash) { LastHash[r] = Hash(gdi); if (LastHash.Count > 64) LastHash.Clear(); }
        long end = System.Diagnostics.Stopwatch.GetTimestamp();
        return new Outcome(gdi, new JsonInfo("gdi-fallback", reason, requestQpc, present, previous, accumulated, acquireReturn,
            checkedPx, mismatch, dxgiMs, Ms(requestQpc, end)));
    }

    private static DxgiCapture.AcquireKind SafeKind()
    {
        try { return _session!.LastAcquire(); } catch { return DxgiCapture.AcquireKind.Error; }
    }

    /// <summary>Read the probe rows and columns again with GDI (each line its own
    /// BitBlt) and compare them with the same lines of the DXGI image.</summary>
    private static unsafe (int Checked, int Mismatch, bool Black, bool ProbeBlack) CrossProbe(Bitmap dxgi, Rectangle r, int[] rows, int[] cols)
    {
        int total = 0, bad = 0;
        bool allBlack = true, probeAllBlack = true;
        var data = dxgi.LockBits(new Rectangle(0, 0, dxgi.Width, dxgi.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            void Compare(Bitmap line, int ox, int oy, bool horizontal)
            {
                var ld = line.LockBits(new Rectangle(0, 0, line.Width, line.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int n = horizontal ? line.Width : line.Height;
                    var a = new byte[n * 4];
                    var g = new byte[n * 4];
                    for (int i = 0; i < n; i++)
                    {
                        int px = horizontal ? ox + i : ox, py = horizontal ? oy : oy + i;
                        byte* src = (byte*)data.Scan0 + py * data.Stride + px * 4;
                        byte* gp = horizontal ? (byte*)ld.Scan0 + i * 4 : (byte*)ld.Scan0 + i * ld.Stride;
                        for (int k = 0; k < 4; k++) { a[i * 4 + k] = src[k]; g[i * 4 + k] = gp[k]; }
                    }
                    total += n;
                    bad += FreshGuard.Mismatch(a, g, ProbeTolerance);
                    allBlack &= FreshGuard.IsBlack(a);
                    probeAllBlack &= FreshGuard.IsBlack(g);
                }
                finally { line.UnlockBits(ld); }
            }
            foreach (int row in rows)
            {
                using var line = DesktopOps.CaptureBitmap(r.X, r.Y + row, r.Width, 1);
                Compare(line, 0, row, true);
            }
            foreach (int col in cols)
            {
                using var line = DesktopOps.CaptureBitmap(r.X + col, r.Y, 1, r.Height);
                Compare(line, col, 0, false);
            }
        }
        finally { dxgi.UnlockBits(data); }
        return (total, bad, allBlack, probeAllBlack);
    }

    private static string Hash(Bitmap bmp)
    {
        var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            using var h = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var row = new byte[bmp.Width * 4];
            for (int y = 0; y < bmp.Height; y++)
            {
                Marshal.Copy(d.Scan0 + y * d.Stride, row, 0, row.Length);
                h.AppendData(row);
            }
            return Convert.ToHexString(h.GetHashAndReset());
        }
        finally { bmp.UnlockBits(d); }
    }
}
