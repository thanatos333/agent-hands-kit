using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DesktopAgent;

// A small non-activating window. Complementary rows catch obscured/torn markers.
// IDs count submitted draws, including any coalesced by the desktop compositor.
internal sealed partial class FrameProbe : Form
{
    const int Bits = 16, Cell = 8;
    readonly long[] submitted = new long[1 << Bits];
    int id;

    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int key, out int value, int size);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    private void PrepareMarker()
    {
        // Another topmost window can cover the marker even after Show().
        // Raise only our probe once, without changing focus or geometry.
        const uint noSize = 1, noMove = 2, noActivate = 0x10;
        if (!SetWindowPos(Handle, -1, 0, 0, 0, 0, noSize | noMove | noActivate))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var origin = PointToScreen(Point.Empty);
        var start = Stopwatch.GetTimestamp();
        do
        {
            Refresh();
            Marshal.ThrowExceptionForHR(DwmFlush());
            using var sample = DesktopOps.CaptureBitmap(origin.X, origin.Y, Bits*Cell, Cell*2);
            if (Decode(sample) == id) return;
            Thread.Sleep(10);
        } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 300);
        DwmGetWindowAttribute(Handle, 14, out int cloaked, sizeof(int));
        throw new InvalidOperationException($"Marker not visible at {origin} (cloaked={cloaked}). Check overlapping windows.");
    }

    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(nint dc, int cap);

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x20; // no activate, transparent
            return p;
        }
    }

    FrameProbe()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(24, 24, Bits * Cell, Cell * 2);
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
    }

    internal static void Draw(Graphics g, int number)
    {
        int gray = number ^ (number >> 1);
        g.Clear(Color.FromArgb(40, 40, 40));
        using var brush = new SolidBrush(Color.FromArgb(190, 190, 190));
        for (int i = 0; i < Bits; ++i)
            g.FillRectangle(brush, i * Cell, ((gray >> i) & 1) * Cell, Cell, Cell);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Draw(e.Graphics, id);
        if (tracking) DrawTracking(e.Graphics);
        if (multi)
        {
            DrawObjects(e.Graphics, id, paced);
            var pending = command;
            e.Graphics.FillRectangle(Brushes.Magenta, pending.Adaptive - 2, 35, 5, 5);
            e.Graphics.FillRectangle(Brushes.Cyan, pending.Fixed - 2, 56, 5, 5);
            e.Graphics.FillRectangle(Brushes.Orange, pending.Direct - 2, 65, 5, 5);
            Volatile.Write(ref painted[id % painted.Length], pending);
        }
    }

    internal static int Decode(Bitmap image)
    {
        int gray = 0;
        for (int i = 0; i < Bits; ++i)
        {
            int x = i * Cell + Cell / 2;
            int diff = image.GetPixel(x, Cell + Cell / 2).R - image.GetPixel(x, Cell / 2).R;
            if (Math.Abs(diff) < 60) return -1;
            if (diff > 0) gray |= 1 << i;
        }
        int number = 0;
        for (; gray != 0; gray >>= 1) number ^= gray;
        return number;
    }

    internal static void Run(bool dispatch = false, bool tracking = false, bool recovery = false, bool pipeline = false,
        bool gpuColor = false, bool gpuTrack = false, bool multi = false, bool paced = false, bool rate = false)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var target = new FrameProbe();
        target.tracking = tracking;
        target.multi = multi;
        target.paced = paced;
        target.recovery = recovery;
        if (tracking || multi) target.ClientSize = new Size(320, 72);
        target.Show();
        if (gpuTrack || multi || rate) target.PrepareMarker();
        int refreshHz = 0;
        using (var g = target.CreateGraphics())
        {
            var dc = g.GetHdc();
            try { refreshHz = GetDeviceCaps(dc, 116); Console.WriteLine($"Primary display {refreshHz}Hz"); }
            finally { g.ReleaseHdc(dc); }
        }
        var origin = target.PointToScreen(Point.Empty);
        int[] rect = [origin.X, origin.Y, 520, 170];
        bool raised = NativeMethods.timeBeginPeriod(1) == 0;
        try
        {
            var reader = Task.Run(() =>
            {
                if (rate) { target.MeasureRate(origin, refreshHz); return; }
                if (gpuColor) { MeasureColor(origin); return; }
                if (multi) { MeasureObjects(origin, target); return; }
                if (gpuTrack) { MeasureTracking(origin); return; }
                if (pipeline)
                {
                    foreach (bool asyncRead in new[] { false, true, true, false })
                    {
                        using var phase = new ShadowCapture(() => new DxgiCapture(), DesktopOps.CaptureBitmap);
                        target.Measure(phase, rect, true, false, asyncRead);
                    }
                    return;
                }
                using var path = new ShadowCapture(() => new DxgiCapture(), DesktopOps.CaptureBitmap);
                if (tracking)
                {
                    target.Follow(path, [origin.X, origin.Y, 320, 72]);
                    if (recovery) target.Follow(path, [origin.X, origin.Y, 320, 72], 24);
                    return;
                }
                foreach (bool events in dispatch ? new[] { true, true } : new[] { false, true, true, false })
                    target.Measure(path, rect, events, dispatch);
            });
            long firstDraw = Stopwatch.GetTimestamp();
            while (!reader.IsCompleted)
            {
                Application.DoEvents();
                if (target.IsDisposed) break;
                if (paced)
                {
                    double remaining = target.id * 1000.0 / 60 - Stopwatch.GetElapsedTime(firstDraw).TotalMilliseconds;
                    if (remaining >= 1) Thread.Sleep((int)remaining);
                }
                if (++target.id >= target.submitted.Length) throw new InvalidOperationException("ID overflow");
                Volatile.Write(ref target.submitted[target.id], Stopwatch.GetTimestamp());
                target.Refresh();
                Marshal.ThrowExceptionForHR(DwmFlush());
            }
            reader.GetAwaiter().GetResult();
        }
        finally { if (raised) NativeMethods.timeEndPeriod(1); }
    }

    void Measure(ShadowCapture path, int[] rect, bool events, bool dispatch, bool asyncRead = false)
    {
        using var sink = dispatch ? new DispatchProbe(this) : null;
        var color = new WatchOps.Detector { Kind = "color", Color = "#BEBEBE", Tol = 20 };
        var latency = new List<double>();
        var afterAcquire = new List<double>();
        int first = 0, last = 0, duplicate = 0, invalid = 0, ticks = 0;
        long fallback = path.Fallbacks;
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 3250)
        {
            long start = Stopwatch.GetTimestamp();
            path.Begin(true, events, asyncRead ? this : null);
            long acquired = Stopwatch.GetTimestamp();
            try
            {
                if (timer.ElapsedMilliseconds >= 250)
                {
                    ++ticks;
                    if (path.ShouldScore(rect))
                    {
                        using var frame = new ReflexTick(path.Capture);
                        var bmp = frame.Get(rect);
                        if (path.Owns(rect)) acquired = path.AcquiredAt;
                        WatchOps.Score(color, bmp);
                        long end = Stopwatch.GetTimestamp();
                        int current = Decode(bmp);
                        if (current <= 0 || current < last || Volatile.Read(ref submitted[current]) == 0) ++invalid;
                        else if (current == last) ++duplicate;
                        else
                        {
                            if (first == 0) first = current;
                            last = current;
                            latency.Add(Stopwatch.GetElapsedTime(submitted[current], end).TotalMilliseconds);
                            afterAcquire.Add(Stopwatch.GetElapsedTime(acquired, end).TotalMilliseconds);
                            sink?.Schedule(acquired);
                        }
                    }
                }
                else if (path.ShouldScore(rect))
                {
                    using var warm = path.Capture(rect[0], rect[1], rect[2], rect[3]);
                    WatchOps.Score(color, warm);
                }
            }
            finally { path.End(); }
            int delay = path.Delay(4, Stopwatch.GetElapsedTime(start).TotalMilliseconds, true, events);
            if (delay > 0) Thread.Sleep(delay);
        }
        timer.Stop();
        if (latency.Count < 2 || path.Errors != 0)
            throw new InvalidOperationException($"No valid DXGI sequence: {path.LastError}, invalid={invalid}");
        latency.Sort();
        afterAcquire.Sort();
        int n = latency.Count;
        double seconds = timer.Elapsed.TotalSeconds - 0.25;
        sink?.Summarize();
        if (asyncRead && path.Queue.Delivered == 0) throw new Exception("no async completions");
        if (asyncRead && (invalid > 0 || duplicate > 0)) throw new Exception($"invalid={invalid} duplicates={duplicate}");
        Console.WriteLine($"Async={asyncRead} delivered={path.Queue.Delivered} dropped={path.Queue.Dropped} full={path.Queue.Full} deferred={path.Queue.Deferred} acquire-score over5ms={afterAcquire.FindAll(ms => ms > 5).Count}/{n}");
        Console.WriteLine($"{(events ? "event" : "periodic")} ticks={ticks} unique={n} rate={n/seconds:F1}Hz gaps={last-first+1-n} duplicate={duplicate} invalid={invalid} gdi={path.Fallbacks-fallback} submit-score p50/p95={latency[n/2]:F2}/{latency[n*95/100]:F2}ms copy-score p95={afterAcquire[n*95/100]:F2}ms");
    }
}
