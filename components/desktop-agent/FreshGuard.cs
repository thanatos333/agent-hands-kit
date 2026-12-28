namespace DesktopAgent;

/// <summary>Speed-adopt item 1 (SPEC-5 follow-up): the pure decision logic of the
/// guarded DXGI screenshot route. A DXGI frame is used only when every check
/// passes; any doubt sends the request to GDI (BitBlt), which stays the
/// reference. Clean implementation of published ideas: dirty-frame-only use
/// (VeriPane, MIT), black-frame detection with GDI fallback (Dive Makeup,
/// Apache-2.0), DXGI with BitBlt fallback (Orbiter, MIT). No code was taken.</summary>
internal static class FreshGuard
{
    /// <summary>What the worker learned about one acquired frame.</summary>
    internal sealed record Facts(
        bool Acquired,          // AcquireNextFrame returned a desktop image (not timeout/cursor/protected)
        string? AcquireNote,    // why not, when !Acquired
        uint Accumulated,       // DXGI_OUTDUPL_FRAME_INFO.AccumulatedFrames
        long PresentQpc,        // LastPresentTime
        long PreviousPresentQpc,// LastPresentTime of the previous DXGI frame this route used (0 = none)
        bool InsidePrimary,     // the requested rect lies inside the duplicated output
        bool Black,             // the DXGI pixels are (near) black
        bool ProbeBlack,        // the GDI probe of the same pixels is (near) black too
        bool AfterChange,       // the caller says the screen was just changed
        bool SameHashAsLast,    // DXGI pixels identical to the last image returned for this rect
        int ProbeChecked,       // pixels compared against an independent GDI read
        int ProbeMismatch);     // of which differed beyond tolerance

    /// <summary>Null = the DXGI frame may be returned; otherwise the fallback reason.</summary>
    internal static string? Reject(Facts f)
    {
        if (!f.InsidePrimary) return "outside-primary-output";
        if (!f.Acquired) return f.AcquireNote ?? "no-frame";
        if (f.Accumulated == 0) return "not-dirty";
        if (f.PresentQpc <= 0) return "no-present-time";
        if (f.PreviousPresentQpc > 0 && f.PresentQpc <= f.PreviousPresentQpc) return "present-not-advanced";
        if (f.Black && !f.ProbeBlack) return "black-frame";
        if (f.AfterChange && f.SameHashAsLast) return "unchanged-after-change";
        if (f.ProbeChecked == 0) return "probe-empty";
        if (f.ProbeMismatch > 0) return "gdi-probe-mismatch";
        return null;
    }

    /// <summary>Rows and columns (indices into a w×h image) the GDI cross-probe reads:
    /// up to n evenly spaced rows and n columns, always including the edges.</summary>
    internal static (int[] Rows, int[] Cols) ProbeLines(int w, int h, int n = 8)
    {
        static int[] Spread(int len, int n)
        {
            if (len <= 0) return [];
            int k = Math.Min(n, len);
            if (k == 1) return [0];
            return Enumerable.Range(0, k).Select(i => (int)Math.Round(i * (len - 1) / (double)(k - 1))).Distinct().ToArray();
        }
        return (Spread(h, n), Spread(w, n));
    }

    /// <summary>Compare two BGRA pixel runs; count pixels whose B, G or R differ by more than tol.</summary>
    internal static int Mismatch(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int tol)
    {
        if (a.Length != b.Length || a.Length % 4 != 0) throw new ArgumentException("pixel runs differ in size");
        int bad = 0;
        for (int i = 0; i < a.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > tol || Math.Abs(a[i + 1] - b[i + 1]) > tol || Math.Abs(a[i + 2] - b[i + 2]) > tol)
                bad++;
        return bad;
    }

    /// <summary>True when every sampled BGRA pixel is at or below the threshold in all channels.</summary>
    internal static bool IsBlack(ReadOnlySpan<byte> pixels, int threshold = 8)
    {
        for (int i = 0; i + 3 < pixels.Length; i += 4)
            if (pixels[i] > threshold || pixels[i + 1] > threshold || pixels[i + 2] > threshold) return false;
        return pixels.Length >= 4;
    }

    /// <summary>The backend names the screenshot request accepts.</summary>
    internal static string ParseBackend(string? requested, string? envDefault)
    {
        string b = (requested ?? envDefault ?? "gdi").Trim().ToLowerInvariant();
        return b switch
        {
            "gdi" or "" => "gdi",
            "dxgi-guarded" or "dxgi" => "dxgi-guarded",
            _ => throw new ArgumentException("backend must be gdi or dxgi-guarded"),
        };
    }
}
