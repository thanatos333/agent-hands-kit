using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>JournalCore tests: outcome classification (including the
/// pre-execution code set that keeps a refused request from blocking
/// its own retry), the operationId duplicate guard, query filtering,
/// payload-free target derivation, and JSON round-tripping. No
/// desktop, no files: entries are hand-built records.</summary>
internal static class JournalCoreTests
{
    private static JsonObject Req(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JournalCore.Entry E(long seq, string action, string? op, string result,
        bool executed = true, string? code = null) =>
        new(seq, "2026-12-20T10:00:00.000+09:00", action, op, "", result, code, executed, null, null, null);

    internal static void Run(Action<string, bool> check)
    {
        // --- ClassifySuccess
        var vpass = (JsonObject)JsonNode.Parse("""{"verdict":"pass","evidenceId":"v12"}""")!;
        check("journal success verify pass + evidence",
            JournalCore.ClassifySuccess("verify", vpass) == ("pass", "v12"));
        var vfail = (JsonObject)JsonNode.Parse("""{"verdict":"fail"}""")!;
        check("journal success verify fail verdict kept",
            JournalCore.ClassifySuccess("verify", vfail).Item1 == "fail");
        check("journal success plain action is ok",
            JournalCore.ClassifySuccess("click", new JsonObject()) == ("ok", null));
        check("journal success verify without verdict is ok",
            JournalCore.ClassifySuccess("verify", new JsonObject()).Item1 == "ok");

        // --- ClassifyFailure
        check("journal failure BAD_ARGUMENT is pre-execution",
            JournalCore.ClassifyFailure("BAD_ARGUMENT", "bad") == ("error", false));
        check("journal failure DESKTOP_LEASED is pre-execution",
            JournalCore.ClassifyFailure("DESKTOP_LEASED", "leased") == ("error", false));
        check("journal failure REF_TARGET_GONE is pre-execution",
            JournalCore.ClassifyFailure("REF_TARGET_GONE", "gone") == ("error", false));
        check("journal failure DUPLICATE_OPERATION is pre-execution",
            JournalCore.ClassifyFailure("DUPLICATE_OPERATION", "dup") == ("error", false));
        check("journal failure paste readback codes are pre-execution",
            JournalCore.ClassifyFailure("PASTE_READBACK_MISMATCH", "mismatch") == ("error", false));
        check("journal failure other coded error may have executed",
            JournalCore.ClassifyFailure("STEP_FAILED", "step blew up") == ("unknown", true));
        check("journal failure uncoded unknown-element is pre-execution",
            JournalCore.ClassifyFailure(null, "unknown element id 'e5' — take a snapshot") == ("error", false));
        check("journal failure uncoded locked desktop is pre-execution",
            JournalCore.ClassifyFailure(null, "desktop is locked or on the secure desktop") == ("error", false));
        check("journal failure uncoded other may have executed",
            JournalCore.ClassifyFailure(null, "the element died mid-click") == ("unknown", true));

        // --- Blocks / FindBlocker
        check("journal blocks ok/pass/fail/unknown when executed",
            JournalCore.Blocks(E(1, "click", "op", "ok")) &&
            JournalCore.Blocks(E(2, "verify", "op", "pass")) &&
            JournalCore.Blocks(E(3, "verify", "op", "fail")) &&
            JournalCore.Blocks(E(4, "click", "op", "unknown")));
        check("journal does not block errors or unexecuted",
            !JournalCore.Blocks(E(1, "click", "op", "error", executed: false)) &&
            !JournalCore.Blocks(E(2, "click", "op", "unknown", executed: false)));
        var entries = new List<JournalCore.Entry>
        {
            E(1, "click", "op-1", "error", executed: false, code: "BAD_ARGUMENT"),
            E(2, "click", "op-1", "ok"),
            E(3, "click", "op-2", "ok"),
            E(4, "snapshot", null, "ok"),
        };
        check("journal blocker skips the refused attempt and finds the executed one",
            JournalCore.FindBlocker(entries, "op-1")!.Seq == 2);
        check("journal blocker is per-operationId",
            JournalCore.FindBlocker(entries, "op-2")!.Seq == 3 &&
            JournalCore.FindBlocker(entries, "op-absent") == null);

        // --- Filter
        check("journal filter by sinceSeq is strict",
            JournalCore.Filter(entries, 2, null, null, 50).Select(e => e.Seq).SequenceEqual(new long[] { 3, 4 }));
        check("journal filter by action",
            JournalCore.Filter(entries, null, "click", null, 50).Count == 3);
        check("journal filter by operationId",
            JournalCore.Filter(entries, null, null, "op-1", 50).Count == 2);
        check("journal filter limit keeps the most recent",
            JournalCore.Filter(entries, null, null, null, 2).Select(e => e.Seq).SequenceEqual(new long[] { 3, 4 }));
        check("journal filter limit clamps",
            JournalCore.Filter(entries, null, null, null, 0).Count == 4);

        // --- DeriveTarget: whitelist only, payloads never leak
        var pasteReq = Req("""{"action":"paste","text":"SECRET BODY TEXT","window":"C0 Mock"}""");
        string t1 = JournalCore.DeriveTarget(pasteReq, null);
        check("journal target never contains pasted text",
            !t1.Contains("SECRET") && t1.Contains("win:C0 Mock"));
        var clickReq = Req("""{"action":"click","element":"e12","ref":"r3"}""");
        check("journal target carries ref and element ids",
            JournalCore.DeriveTarget(clickReq, null) == "ref:r3 el:e12");
        var linksData = (JsonObject)JsonNode.Parse("""{"count":42}""")!;
        check("journal target carries links count",
            JournalCore.DeriveTarget(Req("""{"action":"links"}"""), linksData) == "links:42");
        var verifyReq = Req("""{"action":"verify","checks":[{"id":"a"},{"id":"b"}]}""");
        check("journal target carries verify check count",
            JournalCore.DeriveTarget(verifyReq, null) == "checks:2");

        // --- DeriveNote
        var refsData = (JsonObject)JsonNode.Parse("""{"refsStored":3,"refsFirst":"r10","refsLast":"r12"}""")!;
        check("journal note records the stored ref range",
            JournalCore.DeriveNote("links", Req("""{"action":"links","storeRefs":true}"""), refsData) == "refs r10..r12 (3 stored)");
        check("journal note empty for plain links",
            JournalCore.DeriveNote("links", Req("""{"action":"links"}"""), linksData) == null);

        // --- JSON round trip
        var full = new JournalCore.Entry(7, "2026-12-20T10:00:00.000+09:00", "verify", "op-9",
            "win:C0 Mock checks:2", "pass", null, true, "v31", null, null);
        var back = JournalCore.FromJson(JournalCore.ToJson(full));
        check("journal json round trip", back == full);
        var minimal = JournalCore.FromJson((JsonObject)JsonNode.Parse(
            """{"seq":3,"ts":"2026-12-20T10:00:00.000+09:00","action":"click","result":"ok"}""")!);
        check("journal json tolerates missing optionals",
            minimal != null && minimal.Seq == 3 && minimal.OperationId == null && !minimal.Executed);
        check("journal json rejects garbage",
            JournalCore.FromJson((JsonObject)JsonNode.Parse("""{"seq":"x"}""")!) == null &&
            JournalCore.FromJson(new JsonObject()) == null);
        var withErr = new JournalCore.Entry(8, "2026-12-20T10:00:00.000+09:00", "open-ref", "op-10",
            "ref:r5", "error", "REF_TARGET_GONE", false, null, "r5", "no element still points there");
        check("journal json round trip with error fields",
            JournalCore.FromJson(JournalCore.ToJson(withErr)) == withErr);
    }
}
