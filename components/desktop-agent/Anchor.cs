using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>
/// v1.7: window anchors and environment fingerprints for detectors.
///
/// Field lesson (2026-12 prototype, E2 in design/ai-onboarding.md): detectors were defined in absolute screen pixels;
/// when the game window moved, they silently looked at the wrong place. An anchored detector's rect is relative to the
/// client area of a window (selected by process name or title); the watcher resolves that window every tick (cached),
/// and if it is gone or minimized the detector is idle rather than scoring whatever is now at those coordinates.
///
/// A fingerprint (monitor layout and DPI, the anchor's client size, the app's file version) is stored with every
/// calibration; a mismatch makes the detector stale (no rights) until it is verified again.
/// </summary>
internal static class Anchor
{
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out NativeMethods.RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);

    public sealed record Resolved(long Hwnd, int X, int Y, int W, int H, string Process, string Title);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, long> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Client area of a window in screen pixels, or null if the window is gone, hidden or minimized.</summary>
    public static (int X, int Y, int W, int H)? ClientRect(long hwnd)
    {
        var h = new IntPtr(hwnd);
        if (!IsWindow(h) || !IsWindowVisible(h) || NativeMethods.IsIconic(h)) return null;
        if (!GetClientRect(h, out var rc)) return null;
        var p = new POINT();
        if (!ClientToScreen(h, ref p)) return null;
        int w = rc.Right - rc.Left, hh = rc.Bottom - rc.Top;
        if (w <= 0 || hh <= 0) return null;
        return (p.X, p.Y, w, hh);
    }

    /// <summary>Resolve an anchor selector: a numeric hwnd, a process name (exact, case-insensitive, without .exe),
    /// or a title substring. Process names are preferred because hwnds change on every start. With several matches,
    /// the largest visible window wins (main window over tool windows), ties to the foreground one.</summary>
    public static Resolved? Resolve(string selector, bool useCache = true)
    {
        if (useCache)
        {
            long cached;
            lock (CacheLock) Cache.TryGetValue(selector, out cached);
            if (cached != 0 && ClientRect(cached) is { } cr)
                return new Resolved(cached, cr.X, cr.Y, cr.W, cr.H, "", "");
        }
        DesktopOps.WinInfo? win = null;
        var wins = DesktopOps.GetWindows(includeCloaked: false).Where(w => !w.Minimized).ToList();
        if (long.TryParse(selector, out long hv)) win = wins.FirstOrDefault(w => w.Hwnd == hv);
        else
        {
            string proc = selector.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? selector[..^4] : selector;
            var byProc = wins.Where(w => string.Equals(w.ProcessName, proc, StringComparison.OrdinalIgnoreCase)).ToList();
            var cands = byProc.Count > 0 ? byProc : wins.Where(w => w.Title.Contains(selector, StringComparison.OrdinalIgnoreCase)).ToList();
            win = cands.OrderByDescending(w => (long)w.Width * w.Height).ThenByDescending(w => w.Foreground).FirstOrDefault();
        }
        if (win == null) return null;
        if (ClientRect(win.Hwnd) is not { } c) return null;
        lock (CacheLock) Cache[selector] = win.Hwnd;
        return new Resolved(win.Hwnd, c.X, c.Y, c.W, c.H, win.ProcessName, win.Title);
    }

    /// <summary>Resolve or throw ANCHOR_NOT_FOUND with a runnable next step.</summary>
    public static Resolved Require(string selector)
    {
        return Resolve(selector, useCache: false) ?? throw new AgentError("ANCHOR_NOT_FOUND",
            $"no visible, non-minimized window matches anchor '{selector}' (process name, title substring or hwnd)",
            "run `windows` and use the process name of the target (e.g. --anchor notepad); restore it if minimized",
            new JsonObject { ["anchor"] = selector });
    }

    /// <summary>Screen rect of a detector rect (client-relative if anchored). Null: anchor not available now.</summary>
    public static int[]? ScreenRect(int[] rect, string? anchor)
    {
        if (anchor == null) return rect;
        var r = Resolve(anchor);
        if (r == null) return null;
        return new[] { r.X + rect[0], r.Y + rect[1], rect[2], rect[3] };
    }

    // ------------------------------------------------------------ fingerprint
    /// <summary>What the calibration depends on. Compared field by field; any difference -> stale.</summary>
    public static JsonObject Fingerprint(string? anchor)
    {
        var fp = new JsonObject();
        var vs = DesktopOps.VirtualScreenRect();
        fp["virtualScreen"] = $"{vs.x},{vs.y},{vs.w}x{vs.h}";
        try
        {
            fp["monitors"] = string.Join(";", DesktopOps.GetMonitors()
                .Select(m => $"{m["x"]},{m["y"]},{m["width"]}x{m["height"]}@{m["dpi"]}").OrderBy(s => s));
        }
        catch { }
        if (anchor != null && Resolve(anchor, useCache: false) is { } r)
        {
            fp["anchorClient"] = $"{r.W}x{r.H}";
            try { fp["anchorDpi"] = (int)GetDpiForWindow(new IntPtr(r.Hwnd)); } catch { }
            try
            {
                NativeMethods.GetWindowThreadProcessId(new IntPtr(r.Hwnd), out uint pid);
                using var p = Process.GetProcessById((int)pid);
                string? path = p.MainModule?.FileName;
                if (path != null)
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    fp["app"] = $"{Path.GetFileName(path)} {vi.FileVersion}".Trim();
                }
            }
            catch { /* elevated or protected process: version not readable, not compared */ }
        }
        return fp;
    }

    /// <summary>Differences between a stored and a current fingerprint, as "field: was -> now" lines.
    /// Fields missing on either side are not compared (e.g. an unreadable app version).</summary>
    public static List<string> Diff(JsonObject? stored, JsonObject now)
    {
        var diffs = new List<string>();
        if (stored == null) return diffs;
        foreach (var kv in stored)
        {
            if (!now.ContainsKey(kv.Key)) continue;   // e.g. the anchor window is not open now: absent, not changed
            string a = kv.Value?.ToJsonString() ?? "", b = now[kv.Key]?.ToJsonString() ?? "";
            if (a != b) diffs.Add($"{kv.Key}: {kv.Value} -> {now[kv.Key]}");
        }
        return diffs;
    }
}
