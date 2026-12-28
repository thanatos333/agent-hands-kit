using DesktopAgent;
using F = DesktopAgent.FreshGuard.Facts;

internal static class FreshGuardTests
{
    internal static void Run(Action<string, bool> check)
    {
        var ok = new F(true, null, 1, 2000, 1000, true, false, false, false, false, 128, 0);
        check("fresh: a new dirty frame that matches the GDI probe is used", FreshGuard.Reject(ok) == null);
        check("fresh: outside the duplicated output -> gdi", FreshGuard.Reject(ok with { InsidePrimary = false }) == "outside-primary-output");
        check("fresh: no new frame (timeout) -> gdi", FreshGuard.Reject(ok with { Acquired = false, AcquireNote = "no-new-frame" }) == "no-new-frame");
        check("fresh: cursor-only update -> gdi", FreshGuard.Reject(ok with { Acquired = false, AcquireNote = "cursor-only-update" }) == "cursor-only-update");
        check("fresh: zero accumulated frames -> gdi", FreshGuard.Reject(ok with { Accumulated = 0 }) == "not-dirty");
        check("fresh: no present time -> gdi", FreshGuard.Reject(ok with { PresentQpc = 0 }) == "no-present-time");
        check("fresh: present time not advanced -> gdi", FreshGuard.Reject(ok with { PresentQpc = 1000 }) == "present-not-advanced");
        check("fresh: present time older than before -> gdi", FreshGuard.Reject(ok with { PresentQpc = 900 }) == "present-not-advanced");
        check("fresh: first frame (no previous) is allowed", FreshGuard.Reject(ok with { PreviousPresentQpc = 0 }) == null);
        check("fresh: black DXGI but not black on GDI -> gdi", FreshGuard.Reject(ok with { Black = true }) == "black-frame");
        check("fresh: black on both is a black screen, not an anomaly", FreshGuard.Reject(ok with { Black = true, ProbeBlack = true }) == null);
        check("fresh: identical image right after a change -> gdi", FreshGuard.Reject(ok with { AfterChange = true, SameHashAsLast = true }) == "unchanged-after-change");
        check("fresh: identical image without a claimed change is fine", FreshGuard.Reject(ok with { SameHashAsLast = true }) == null);
        check("fresh: a single probe mismatch -> gdi", FreshGuard.Reject(ok with { ProbeMismatch = 1 }) == "gdi-probe-mismatch");
        check("fresh: an empty probe never passes", FreshGuard.Reject(ok with { ProbeChecked = 0 }) == "probe-empty");

        var (rows, cols) = FreshGuard.ProbeLines(1920, 1080);
        check("probe: 8 rows and 8 cols incl. both edges", rows.Length == 8 && cols.Length == 8 && rows[0] == 0 && rows[^1] == 1079 && cols[^1] == 1919);
        var (r1, c1) = FreshGuard.ProbeLines(3, 1);
        check("probe: tiny rect uses every line once", r1.SequenceEqual([0]) && c1.SequenceEqual([0, 1, 2]));
        check("probe: empty rect gives no lines", FreshGuard.ProbeLines(0, 0).Rows.Length == 0);

        byte[] a = [10, 20, 30, 255, 0, 0, 0, 255], b = [12, 20, 33, 0, 0, 0, 9, 255];
        check("mismatch: within tolerance 3 except one channel beyond", FreshGuard.Mismatch(a, b, 3) == 1);
        check("mismatch: alpha is ignored", FreshGuard.Mismatch([1, 2, 3, 0], [1, 2, 3, 255], 0) == 0);
        bool threw = false; try { FreshGuard.Mismatch(a, [1, 2, 3, 4], 0); } catch (ArgumentException) { threw = true; }
        check("mismatch: size mismatch throws", threw);
        check("black: dark pixels are black", FreshGuard.IsBlack([0, 3, 8, 255, 1, 1, 1, 0]));
        check("black: one lit pixel is not black", !FreshGuard.IsBlack([0, 0, 0, 255, 0, 9, 0, 255]));
        check("black: empty is not black", !FreshGuard.IsBlack([]));

        check("backend: default gdi", FreshGuard.ParseBackend(null, null) == "gdi");
        check("backend: env default honoured", FreshGuard.ParseBackend(null, "dxgi-guarded") == "dxgi-guarded");
        check("backend: request wins over env", FreshGuard.ParseBackend("gdi", "dxgi-guarded") == "gdi");
        check("backend: dxgi alias", FreshGuard.ParseBackend("DXGI", null) == "dxgi-guarded");
        threw = false; try { FreshGuard.ParseBackend("wgc", null); } catch (ArgumentException) { threw = true; }
        check("backend: unknown rejected", threw);

        var data = System.Text.Json.Nodes.JsonNode.Parse("""{"captureInfo":{"route":"gdi-fallback","reason":"gdi-probe-mismatch"}}""");
        check("journal: fallback reason recorded for screenshot", JournalCore.DeriveReason("screenshot", data) == "dxgi-fallback: gdi-probe-mismatch");
        check("journal: dxgi route recorded", JournalCore.DeriveReason("screenshot", System.Text.Json.Nodes.JsonNode.Parse("""{"captureInfo":{"route":"dxgi"}}""")) == "dxgi");
        check("journal: plain gdi screenshot has no reason", JournalCore.DeriveReason("screenshot", System.Text.Json.Nodes.JsonNode.Parse("""{"x":0}""")) == null);
    }
}
