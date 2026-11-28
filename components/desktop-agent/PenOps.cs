using System.Runtime.InteropServices;

namespace DesktopAgent;

/// <summary>Virtual pen (pen tablet) input via the Windows Synthetic Pointer
/// API — driver-free, user-mode only. Verified against MediBang Paint Pro on
/// 2026-11-26: pressure 0–1024 maps almost linearly onto brush width
/// (512 → 13px at a 25px pen brush, 1024 → 25px, sin^0.7 taper tracked).
///
/// The synthetic device is created once per server process and reused
/// (creating/destroying it per stroke is both slow and flaky). Pen and mouse
/// are exclusive by design: pen-move requires an active pen-down, and a
/// second pen-down while the pen is down is refused, so a stuck "down" state
/// can never silently merge two strokes.</summary>
internal static class PenOps
{
    private static readonly object PenLock = new();
    private static IntPtr _device = IntPtr.Zero;
    private static bool _down;
    private static int _lastX, _lastY;

    public static bool IsDown { get { lock (PenLock) return _down; } }

    // ------------------------------------------------------------ profiles
    /// <summary>Pressure profiles: generic shapes over the stroke's progress
    /// t (0 = start, 1 = end), scaled by the peak pressure. Only the shape of
    /// pressure along the stroke is decided here — nothing is tuned to a
    /// particular picture or task.
    ///   taper:     sin(pi*t)^0.7   — thin in, thin out (verified shape)
    ///   taper-in:  sin(pi/2*t)^0.7 — thin in, full out
    ///   taper-out: cos(pi/2*t)^0.7 — full in, thin out
    ///   constant:  peak throughout</summary>
    public static readonly string[] ProfileNames = { "taper", "taper-in", "taper-out", "constant" };

    public static uint ProfilePressure(string profile, double t, uint peak)
    {
        double s = profile.ToLowerInvariant() switch
        {
            "taper" => Math.Pow(Math.Sin(Math.PI * t), 0.7),
            "taper-in" => Math.Pow(Math.Sin(Math.PI * 0.5 * t), 0.7),
            "taper-out" => Math.Pow(Math.Cos(Math.PI * 0.5 * t), 0.7),
            "constant" => 1.0,
            _ => throw new InvalidOperationException(
                $"unknown pressure profile '{profile}' (known: {string.Join(", ", ProfileNames)})"),
        };
        if (s < 0) s = 0;
        return (uint)Math.Round(peak * s);
    }

    private static uint ClampPressure(int p) => (uint)Math.Clamp(p, 0, 1024);
    private static uint ContactPressure(int p) => (uint)Math.Clamp(p, 1, 1024);

    // ------------------------------------------------------------ device
    private static IntPtr EnsureDevice()
    {
        if (_device != IntPtr.Zero) return _device;
        _device = NativeMethods.CreateSyntheticPointerDevice(
            NativeMethods.PT_PEN, 1, NativeMethods.POINTER_FEEDBACK_DEFAULT);
        if (_device == IntPtr.Zero)
            throw new InvalidOperationException(
                $"CreateSyntheticPointerDevice failed (win32 error {Marshal.GetLastWin32Error()})");
        return _device;
    }

    // POINTER_TYPE_INFO is marshaled as a raw 128-byte buffer with
    // hand-computed x64 offsets (same layout as the verified prototype):
    //   [0] type=PT_PEN; pointerInfo at [8]: pointerType[8] pointerId[12]
    //   frameId[16] pointerFlags[20] sourceDevice[24] hwndTarget[32]
    //   ptPixelLocation[40,44] ptPixelLocationRaw[56,60];
    //   pen at [104]: penFlags[104] penMask[108] pressure[112].
    private static void W32(byte[] b, int off, uint v) => Array.Copy(BitConverter.GetBytes(v), 0, b, off, 4);
    private static void W32s(byte[] b, int off, int v) => Array.Copy(BitConverter.GetBytes(v), 0, b, off, 4);
    private static void WPtr(byte[] b, int off, IntPtr v) => Array.Copy(BitConverter.GetBytes(v.ToInt64()), 0, b, off, 8);

    private static uint _frameId;

    private static void Inject(IntPtr hwnd, int x, int y, uint flags, uint pressure)
    {
        var b = new byte[128];
        W32(b, 0, NativeMethods.PT_PEN);
        W32(b, 8, NativeMethods.PT_PEN);
        W32(b, 12, 1);                    // pointerId = 1
        // frameId advances per injection like a real pen's sample frames.
        W32(b, 16, ++_frameId);           // frameId
        W32(b, 20, flags);                // pointerFlags
        WPtr(b, 24, IntPtr.Zero);         // sourceDevice
        WPtr(b, 32, hwnd);                // hwndTarget
        W32s(b, 40, x); W32s(b, 44, y);   // ptPixelLocation
        W32s(b, 56, x); W32s(b, 60, y);   // ptPixelLocationRaw
        // dwTime stays 0 (system-assigned): a repeated non-zero dwTime
        // across a rapid injection stream made InjectSyntheticPointerInput
        // fail with win32 error 87 (integration testing, 2026-11-27).
        W32(b, 104, 0);                   // penFlags = none
        W32(b, 108, NativeMethods.PEN_MASK_PRESSURE);
        W32(b, 112, pressure);
        if (!NativeMethods.InjectSyntheticPointerInput(EnsureDevice(), b, 1))
            throw new InvalidOperationException(
                $"InjectSyntheticPointerInput failed (win32 error {Marshal.GetLastWin32Error()})");
    }

    private const uint DOWN_FLAGS = NativeMethods.POINTER_FLAG_DOWN | NativeMethods.POINTER_FLAG_INCONTACT | NativeMethods.POINTER_FLAG_INRANGE;
    private const uint UPDATE_FLAGS = NativeMethods.POINTER_FLAG_UPDATE | NativeMethods.POINTER_FLAG_INCONTACT | NativeMethods.POINTER_FLAG_INRANGE;
    private const uint UP_FLAGS = NativeMethods.POINTER_FLAG_UP;

    // ------------------------------------------------------------ primitives
    public static void PenDown(IntPtr hwnd, int x, int y, int pressure)
    {
        lock (PenLock)
        {
            if (_down) throw new InvalidOperationException("pen is already down; pen-up first (pen and mouse are exclusive)");
            Inject(hwnd, x, y, DOWN_FLAGS, ContactPressure(pressure));
            _down = true; _lastX = x; _lastY = y;
        }
    }

    public static void PenMove(IntPtr hwnd, int x, int y, int pressure)
    {
        lock (PenLock)
        {
            if (!_down) throw new InvalidOperationException("pen is not down; pen-move requires pen-down first (pen and mouse are exclusive)");
            Inject(hwnd, x, y, UPDATE_FLAGS, ContactPressure(pressure));
            _lastX = x; _lastY = y;
        }
    }

    public static void PenUp(IntPtr hwnd)
    {
        lock (PenLock)
        {
            if (!_down) throw new InvalidOperationException("pen is not down; nothing to release");
            Inject(hwnd, _lastX, _lastY, UP_FLAGS, 0);
            _down = false;
        }
    }

    /// <summary>Release the pen unconditionally (sequence-abort safety net).
    /// Returns true when a stuck pen was actually released.</summary>
    public static bool ForceUp(IntPtr hwnd)
    {
        lock (PenLock)
        {
            if (!_down) return false;
            try { Inject(hwnd, _lastX, _lastY, UP_FLAGS, 0); } catch { /* best effort */ }
            _down = false;
            return true;
        }
    }

    /// <summary>Draw one stroke through a polyline. Each point may carry its
    /// own pressure; points without one take the pressure profile (or the
    /// peak when no profile is given). Motion is resampled by arc length and
    /// spread over durationMs with the precise timer, like the mouse path.
    /// The pen is always released, even when an injection fails mid-stroke.</summary>
    public static (int Points, long ActualMs) PenStroke(
        IntPtr hwnd, IReadOnlyList<(int X, int Y, int? Pressure)> points,
        int durationMs, string? profile, int peakPressure)
    {
        if (points.Count == 0) throw new InvalidOperationException("pen-stroke needs at least one point");
        if (profile != null) _ = ProfilePressure(profile, 0.5, 1024); // validate the name up front
        uint peak = ClampPressure(peakPressure);

        // Cumulative arc length, for position/pressure interpolation.
        var cum = new double[points.Count];
        for (int i = 1; i < points.Count; i++)
        {
            double dx = points[i].X - points[i - 1].X, dy = points[i].Y - points[i - 1].Y;
            cum[i] = cum[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }
        double total = cum[^1];

        (int X, int Y, uint P) At(double frac)
        {
            if (points.Count == 1)
            {
                uint p0 = points[0].Pressure.HasValue ? ContactPressure(points[0].Pressure!.Value)
                    : profile != null ? Math.Max(1u, ProfilePressure(profile, 0, peak)) : Math.Max(1u, peak);
                return (points[0].X, points[0].Y, p0);
            }
            double target = frac * total;
            int seg = 1;
            while (seg < cum.Length - 1 && cum[seg] < target) seg++;
            if (total <= 0) seg = 1;
            double segLen = cum[seg] - cum[seg - 1];
            double local = segLen <= 0 ? 0 : (target - cum[seg - 1]) / segLen;
            int x = (int)Math.Round(points[seg - 1].X + (points[seg].X - points[seg - 1].X) * local);
            int y = (int)Math.Round(points[seg - 1].Y + (points[seg].Y - points[seg - 1].Y) * local);
            // Pressure: explicit per-point values interpolate between their
            // anchors; missing ones fall back to the profile / peak.
            uint PressureAt(int idx, double l)
            {
                int? pa = points[idx - 1].Pressure, pb = points[idx].Pressure;
                if (pa.HasValue && pb.HasValue) return ContactPressure((int)Math.Round(pa.Value + (pb.Value - pa.Value) * l));
                if (pb.HasValue) return ContactPressure(pb.Value);
                if (pa.HasValue) return ContactPressure(pa.Value);
                return 0; // marker: use profile
            }
            uint p = PressureAt(seg, local);
            if (p == 0)
                p = profile != null ? Math.Max(1u, ProfilePressure(profile, frac, peak)) : Math.Max(1u, peak);
            return (x, y, p);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        lock (PenLock)
        {
            if (_down) throw new InvalidOperationException("pen is already down; pen-up first (pen and mouse are exclusive)");
            try
            {
                var first = At(0);
                Inject(hwnd, first.X, first.Y, DOWN_FLAGS, first.P);
                _down = true; _lastX = first.X; _lastY = first.Y;
                if (durationMs > 0 && points.Count > 1)
                {
                    while (true)
                    {
                        double frac = Math.Min(1, sw.Elapsed.TotalMilliseconds / durationMs);
                        var s = At(frac);
                        Inject(hwnd, s.X, s.Y, UPDATE_FLAGS, s.P);
                        _lastX = s.X; _lastY = s.Y;
                        if (frac >= 1) break;
                        DesktopOps.PreciseWait(4);
                    }
                }
                else if (points.Count > 1)
                {
                    var last = At(1);
                    Inject(hwnd, last.X, last.Y, UPDATE_FLAGS, last.P);
                    _lastX = last.X; _lastY = last.Y;
                }
                Inject(hwnd, _lastX, _lastY, UP_FLAGS, 0);
                _down = false;
            }
            catch
            {
                if (_down)
                {
                    try { Inject(hwnd, _lastX, _lastY, UP_FLAGS, 0); } catch { /* best effort */ }
                    _down = false;
                }
                throw;
            }
        }
        sw.Stop();
        return (points.Count, sw.ElapsedMilliseconds);
    }
}
