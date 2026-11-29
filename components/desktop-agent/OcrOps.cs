using System.Drawing;
using System.Drawing.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace DesktopAgent;

/// <summary>Screen text search via the built-in Windows OCR engine
/// (Windows.Media.Ocr). Needs the OCR language pack for the requested
/// language; without it TryCreateFromLanguage returns null and we say so.</summary>
internal static class OcrOps
{
    public sealed record TextMatch(int X, int Y, int W, int H, string Line);

    private static string StripSpaces(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static SoftwareBitmap ToSoftwareBitmap(Bitmap bmp)
    {
        // Bitmap -> SoftwareBitmap (PNG round-trip through a WinRT stream).
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras))
        {
            writer.WriteBytes(ms.ToArray());
            writer.StoreAsync().AsTask().GetAwaiter().GetResult();
            writer.DetachStream();
        }
        ras.Seek(0);
        var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
        return decoder.GetSoftwareBitmapAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Windows OCR misses small UI text (~13 px glyphs) in tight crops
    /// (v1.5 finding: "hello 1.5" in a 32 px high textbox strip was not found).
    /// Small regions are enlarged and given a margin first; boxes are mapped back.</summary>
    private static (Bitmap Img, double Factor, int Pad) Prepare(Bitmap bmp)
    {
        int minSide = Math.Min(bmp.Width, bmp.Height);
        double f = minSide >= 200 ? 1.0 : Math.Min(4.0, Math.Max(2.0, 200.0 / Math.Max(1, minSide)));
        if (bmp.Width * f > 4000) f = Math.Max(1.0, 4000.0 / bmp.Width);
        int pad = f > 1.0 ? 16 : 0;
        if (f <= 1.0) return (bmp, 1.0, 0);
        int w = (int)Math.Round(bmp.Width * f), h = (int)Math.Round(bmp.Height * f);
        var big = new Bitmap(w + 2 * pad, h + 2 * pad, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(big))
        {
            // margin in the region's own edge color so no artificial border appears
            g.Clear(bmp.GetPixel(0, 0));
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(bmp, pad, pad, w, h);
        }
        return (big, f, pad);
    }

    private static TextMatch MapBack(TextMatch m, double f, int pad) => f == 1.0 ? m :
        m with { X = (int)((m.X - pad) / f), Y = (int)((m.Y - pad) / f), W = (int)(m.W / f), H = (int)(m.H / f) };

    private static OcrResult Recognize(Bitmap bmp, string? lang)
    {
        var soft = ToSoftwareBitmap(bmp);
        OcrEngine? engine = null;
        if (!string.IsNullOrWhiteSpace(lang))
            engine = OcrEngine.TryCreateFromLanguage(new Language(lang));
        engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine == null)
            throw new InvalidOperationException(
                $"no OCR engine available{(lang != null ? $" for language '{lang}'" : "")}; install the Windows OCR language pack for that language");
        return engine.RecognizeAsync(soft).AsTask().GetAwaiter().GetResult();
    }

    private static TextMatch? LineBox(OcrLine line)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = 0, y1 = 0;
        foreach (var word in line.Words)
        {
            var r = word.BoundingRect;
            x0 = Math.Min(x0, r.X); y0 = Math.Min(y0, r.Y);
            x1 = Math.Max(x1, r.X + r.Width); y1 = Math.Max(y1, r.Y + r.Height);
        }
        if (x1 <= x0) return null;
        return new TextMatch((int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0), line.Text);
    }

    public static TextMatch? FindText(Bitmap bmp, string query, string? lang)
    {
        var (img, f, pad) = Prepare(bmp);
        try
        {
            var result = Recognize(img, lang);
            string needle = StripSpaces(query);
            foreach (var line in result.Lines)
            {
                string hay = StripSpaces(line.Text);
                if (hay.Length == 0 || !hay.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                if (LineBox(line) is TextMatch m) return MapBack(m, f, pad);
            }
            return null;
        }
        finally { if (!ReferenceEquals(img, bmp)) img.Dispose(); }
    }

    /// <summary>v1.5 (look): every recognized line with its box (bitmap coordinates),
    /// top to bottom. Japanese OCR puts spaces between characters; they are removed
    /// when a line is mostly CJK so the text reads naturally and costs fewer tokens.</summary>
    public static List<TextMatch> ReadLines(Bitmap bmp, string? lang)
    {
        var (img, f, pad) = Prepare(bmp);
        var lines = new List<TextMatch>();
        try
        {
            var result = Recognize(img, lang);
            foreach (var line in result.Lines)
            {
                if (LineBox(line) is not TextMatch m) continue;
                string t = m.Line;
                int cjk = t.Count(c => c >= 0x3000);
                if (cjk * 2 >= t.Count(c => !char.IsWhiteSpace(c))) t = CollapseCjkSpaces(t);
                lines.Add(MapBack(m, f, pad) with { Line = t });
            }
        }
        finally { if (!ReferenceEquals(img, bmp)) img.Dispose(); }
        return lines.OrderBy(l => l.Y).ThenBy(l => l.X).ToList();
    }

    private static string CollapseCjkSpaces(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == ' ' && i > 0 && i < s.Length - 1 && (s[i - 1] >= 0x3000 || s[i + 1] >= 0x3000)) continue;
            sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
