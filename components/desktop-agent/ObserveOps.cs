using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Automation;

namespace DesktopAgent;

/// <summary>v1.5 token-saving observation helpers: change-only screenshots
/// (screenshot --changed), image saving with scale/format, and the focused
/// UI Automation element for `look`.</summary>
internal static class ObserveOps
{
    // ------------------------------------------------------------ change tracking
    /// <summary>Last captured frame per key (owner + scope). Kept in memory only;
    /// a server restart simply makes the next --changed call a baseline again.</summary>
    private static readonly Dictionary<string, (Bitmap Frame, int X, int Y)> _last = new();
    private static readonly object Gate = new();

    public sealed record ChangeResult(bool Baseline, bool Changed, int X, int Y, int W, int H,
                                      double ChangedFrac, int ChangedPixels);

    /// <summary>Compare <paramref name="cur"/> (captured at x,y) with the previous frame
    /// stored under <paramref name="key"/> and store cur as the new reference.
    /// Returns the bounding box (screen coords) of pixels that differ by more than
    /// tol in any channel. Changes smaller than minPixels count as "no change"
    /// (a blinking caret or a tooltip tail).</summary>
    public static ChangeResult Compare(string key, Bitmap cur, int x, int y, int tol, int minPixels, bool reset)
    {
        lock (Gate)
        {
            _last.TryGetValue(key, out var prev);
            bool sameGeom = prev.Frame != null && !reset && prev.X == x && prev.Y == y &&
                            prev.Frame.Width == cur.Width && prev.Frame.Height == cur.Height;
            ChangeResult res;
            if (!sameGeom)
            {
                res = new ChangeResult(true, true, x, y, cur.Width, cur.Height, 1.0, cur.Width * cur.Height);
            }
            else
            {
                var (bx0, by0, bx1, by1, n) = DiffBox(prev.Frame!, cur, tol);
                if (n < minPixels)
                    res = new ChangeResult(false, false, x, y, 0, 0, n / (double)(cur.Width * cur.Height), n);
                else
                    res = new ChangeResult(false, true, x + bx0, y + by0, bx1 - bx0 + 1, by1 - by0 + 1,
                                           n / (double)(cur.Width * cur.Height), n);
            }
            prev.Frame?.Dispose();
            _last[key] = (new Bitmap(cur), x, y);
            return res;
        }
    }

    public static void Forget(string key)
    {
        lock (Gate)
        {
            if (_last.Remove(key, out var p)) p.Frame.Dispose();
        }
    }

    private static unsafe (int X0, int Y0, int X1, int Y1, int Count) DiffBox(Bitmap a, Bitmap b, int tol)
    {
        var rect = new Rectangle(0, 0, a.Width, a.Height);
        var da = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1, n = 0;
        try
        {
            for (int yy = 0; yy < a.Height; yy++)
            {
                byte* pa = (byte*)da.Scan0 + yy * da.Stride;
                byte* pb = (byte*)db.Scan0 + yy * db.Stride;
                for (int xx = 0; xx < a.Width; xx++)
                {
                    int o = xx * 4;
                    if (Math.Abs(pa[o] - pb[o]) > tol || Math.Abs(pa[o + 1] - pb[o + 1]) > tol || Math.Abs(pa[o + 2] - pb[o + 2]) > tol)
                    {
                        n++;
                        if (xx < x0) x0 = xx;
                        if (xx > x1) x1 = xx;
                        if (yy < y0) y0 = yy;
                        if (yy > y1) y1 = yy;
                    }
                }
            }
        }
        finally { a.UnlockBits(da); b.UnlockBits(db); }
        return n == 0 ? (0, 0, -1, -1, 0) : (x0, y0, x1, y1, n);
    }

    // ------------------------------------------------------------ saving
    public static DesktopOps.ShotResult Save(Bitmap src, Rectangle crop, string shotsDir, string prefix,
                                             string format, int quality, double scale)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool jpg = format is "jpg" or "jpeg";
        Directory.CreateDirectory(shotsDir);
        string path = Path.Combine(shotsDir, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}{(jpg ? ".jpg" : ".png")}");
        crop.Intersect(new Rectangle(0, 0, src.Width, src.Height));
        int ow = Math.Max(1, (int)Math.Round(crop.Width * scale)), oh = Math.Max(1, (int)Math.Round(crop.Height * scale));
        using var outBmp = new Bitmap(ow, oh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(outBmp))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, new Rectangle(0, 0, ow, oh), crop, GraphicsUnit.Pixel);
        }
        if (jpg)
        {
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            outBmp.Save(path, codec, ep);
        }
        else outBmp.Save(path, ImageFormat.Png);
        return new DesktopOps.ShotResult(path, sw.ElapsedMilliseconds, ow, oh, jpg ? "jpg" : "png");
    }

    /// <summary>Small evidence image for a failure: the given rect, else the
    /// foreground window, at half scale as JPG. Never throws.</summary>
    public static string? FailShot(string shotsDir, int[]? rect)
    {
        try
        {
            int x, y, w, h;
            if (rect is { Length: 4 }) (x, y, w, h) = (rect[0], rect[1], rect[2], rect[3]);
            else
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg == IntPtr.Zero || !NativeMethods.GetWindowRect(fg, out var rc) || rc.Width <= 0 || rc.Height <= 0)
                    (x, y, w, h) = DesktopOps.VirtualScreenRect();
                else (x, y, w, h) = (rc.Left, rc.Top, rc.Width, rc.Height);
            }
            var (vx, vy, vw, vh) = DesktopOps.VirtualScreenRect();
            int cx0 = Math.Max(x, vx), cy0 = Math.Max(y, vy);
            int cx1 = Math.Min(x + w, vx + vw), cy1 = Math.Min(y + h, vy + vh);
            if (cx1 - cx0 < 4 || cy1 - cy0 < 4) return null;
            using var bmp = DesktopOps.CaptureBitmap(cx0, cy0, cx1 - cx0, cy1 - cy0);
            double scale = Math.Min(1.0, Math.Min(0.5, 1280.0 / bmp.Width));
            return Save(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), shotsDir, "fail", "jpg", 70, scale).Path;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------ focus
    /// <summary>The element with keyboard focus: type, name, automation id, value
    /// (truncated) and rectangle. Null when UIA cannot tell.</summary>
    public static Dictionary<string, object>? FocusedInfo()
    {
        try
        {
            var el = AutomationElement.FocusedElement;
            if (el == null) return null;
            var c = el.Current;
            var d = new Dictionary<string, object>
            {
                ["t"] = c.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "",
                ["n"] = c.Name ?? "",
            };
            if (!string.IsNullOrEmpty(c.AutomationId)) d["aid"] = c.AutomationId;
            var r = c.BoundingRectangle;
            if (!r.IsEmpty && !double.IsInfinity(r.X))
                d["r"] = new[] { (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height };
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object vp))
            {
                string v = ((ValuePattern)vp).Current.Value ?? "";
                d["val"] = v.Length > 200 ? v[..200] + "…" : v;
                d["valLen"] = v.Length;
            }
            return d;
        }
        catch { return null; }
    }
}
