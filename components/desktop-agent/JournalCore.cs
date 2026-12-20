using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Phase 2, proposal 7 ("journal"): the pure logic of the
/// server's own structured record of operations and their results.
/// Where the plain action log says "a click was issued", the journal
/// says what was achieved: each entry carries the action, a payload-free
/// target label, the outcome (ok / pass / fail / unknown / error) and —
/// when the caller supplied one — an operationId that acts as an
/// idempotency key. A request whose operationId already has an entry
/// showing the operation may have taken effect is refused
/// (DUPLICATE_OPERATION) instead of being executed twice, which is what
/// makes an interrupted session safe to resume. Payloads (typed text,
/// stored values, bodies) are never recorded — only lengths and labels,
/// enforced by DeriveTarget reading a fixed whitelist of request keys.
/// File persistence lives in JournalOps; everything here is offline
/// and unit-tested.</summary>
internal static class JournalCore
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;
    public const int MaxTargetChars = 90;
    public const int MaxNoteChars = 120;

    /// <summary>Result vocabulary. "unknown" means the call may have
    /// taken effect but the outcome could not be confirmed — it blocks
    /// re-execution exactly like a success, because resending on an
    /// unknown outcome is how duplicates happen.</summary>
    public sealed record Entry(long Seq, string Ts, string Action, string? OperationId,
        string Target, string Result, string? Code, bool Executed, string? EvidenceId,
        string? Ref, string? Note);

    /// <summary>Error codes that prove nothing was executed (the request
    /// was refused before any input ran). A failure carrying one of
    /// these is recorded as result "error" with Executed=false and does
    /// NOT block a retry under the same operationId.</summary>
    public static readonly HashSet<string> PreExecutionCodes = new(StringComparer.Ordinal)
    {
        "BAD_ARGUMENT", "DESKTOP_LEASED", "WINDOW_NOT_FOREGROUND", "WINDOW_NOT_FOUND",
        "WINDOW_AMBIGUOUS", "WINDOW_MISMATCH", "GOAL_BUSY", "LIVE_BUSY", "FOCUS_FAILED",
        "DUPLICATE_OPERATION", "TXN_PRECONDITION_FAILED", "TXN_PRECONDITION_UNKNOWN",
        "REF_UNKNOWN", "REF_EXPIRED", "REF_KIND", "REF_WINDOW_GONE", "REF_TARGET_GONE", "REF_AMBIGUOUS",
        "PASTE_CLIPBOARD_BUSY", "PASTE_READBACK_UNREADABLE", "PASTE_CLIPBOARD_OVERWRITTEN", "PASTE_READBACK_MISMATCH",
    };

    /// <summary>Uncoded failures whose message proves nothing ran
    /// (stale ids, locked desktop, dead window). Any other uncoded
    /// failure is treated as possibly executed.</summary>
    private static readonly string[] NoEffectPrefixes =
    {
        "unknown element id", "desktop is locked", "no foreground window",
        "UI Automation could not attach", "unknown action", "agent is stopped",
    };

    public static (string Result, bool Executed) ClassifyFailure(string? code, string? message)
    {
        if (code != null)
            return PreExecutionCodes.Contains(code) ? ("error", false) : ("unknown", true);
        string m = message ?? "";
        foreach (var p in NoEffectPrefixes)
            if (m.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return ("error", false);
        return ("unknown", true);
    }

    /// <summary>A successful call: verify contributes its three-valued
    /// verdict (and evidence id); a transaction contributes its state
    /// (confirmed -> ok, postcondition-failed -> fail, outcome-unknown
    /// -> unknown; all executed, all blocking a resend); everything
    /// else is "ok".</summary>
    public static (string Result, string? EvidenceId) ClassifySuccess(string action, JsonNode? data)
    {
        if (action == "transaction" && data is JsonObject td &&
            td["state"] is JsonValue sv && sv.TryGetValue<string>(out var st) &&
            st is "confirmed" or "postcondition-failed" or "outcome-unknown")
        {
            string? ev = td["evidenceId"] is JsonValue evv && evv.TryGetValue<string>(out var es) ? es : null;
            return (st switch
            {
                "confirmed" => "ok",
                "postcondition-failed" => "fail",
                _ => "unknown",
            }, ev);
        }
        if (action == "verify" && data is JsonObject d &&
            d["verdict"] is JsonValue v && v.TryGetValue<string>(out var verdict) &&
            verdict is "pass" or "fail" or "unknown")
        {
            string? ev = d["evidenceId"] is JsonValue evv && evv.TryGetValue<string>(out var es) ? es : null;
            return (verdict, ev);
        }
        return ("ok", null);
    }

    /// <summary>An entry blocks re-execution of its operationId when
    /// the operation was actually dispatched and its outcome is a
    /// success, a definite negative (verify fail), or unknown.</summary>
    public static bool Blocks(Entry e) =>
        e.Executed && e.Result is "ok" or "pass" or "fail" or "unknown";

    /// <summary>FindBlocker with the transaction write-ahead rule
    /// (Phase 3): a TXN_STARTED marker blocks like an unknown outcome
    /// — the operation may have run and no conclusion was recorded
    /// (e.g. the server died mid-transaction). A LATER entry that
    /// concludes the same operationId without execution (result
    /// "error", not executed, and not itself a DUPLICATE_OPERATION
    /// refusal) supersedes the marker: it proves the operation was
    /// refused before any input ran, so a corrected retry stays legal.
    /// A conclusive blocking entry always wins over a marker, so the
    /// duplicate report cites the final result. Non-transaction
    /// actions never carry markers and behave exactly as before (the
    /// earliest blocking entry).</summary>
    public static Entry? FindBlocker(IEnumerable<Entry> entries, string operationId)
    {
        Entry? conclusive = null;
        Entry? started = null;
        long notExecutedAt = -1;
        foreach (var e in entries)
        {
            if (e.OperationId != operationId) continue;
            if (e.Code == "TXN_STARTED")
            {
                if (started == null || e.Seq > started.Seq) started = e;
                continue;
            }
            if (Blocks(e))
            {
                if (conclusive == null || e.Seq < conclusive.Seq) conclusive = e;
            }
            else if (e.Result == "error" && !e.Executed && e.Code != "DUPLICATE_OPERATION" &&
                     e.Seq > notExecutedAt)
            {
                notExecutedAt = e.Seq;
            }
        }
        if (conclusive != null) return conclusive;
        if (started != null && notExecutedAt < started.Seq) return started;
        return null;
    }

    /// <summary>A short, payload-free description of what an action
    /// targeted, built ONLY from whitelisted request keys (ref name,
    /// element id, window selector/hwnd, and counts). The request's
    /// text/value/body fields are never read here — that is what keeps
    /// typed content and stored values out of the journal.</summary>
    public static string DeriveTarget(JsonObject req, JsonNode? data)
    {
        var parts = new List<string>();
        try
        {
            if (req["ref"] is JsonValue rv && rv.TryGetValue<string>(out var r)) parts.Add("ref:" + r);
            if (req["element"] is JsonValue ev && ev.TryGetValue<string>(out var el)) parts.Add("el:" + el);
            if (req["window"] is JsonValue wv && wv.TryGetValue<string>(out var w)) parts.Add("win:" + Truncate(w, 40));
            else if (req["hwnd"] is JsonValue hv && hv.TryGetValue<long>(out var h)) parts.Add("hwnd:" + h);
            string? action = req["action"] is JsonValue av && av.TryGetValue<string>(out var a) ? a : null;
            if (action == "links" && data is JsonObject d &&
                d["count"] is JsonValue cv && cv.TryGetValue<int>(out var c)) parts.Add("links:" + c);
            if (action == "verify" && req["checks"] is JsonArray arr) parts.Add("checks:" + arr.Count);
            if (action == "transaction")
            {
                if (req["targetRef"] is JsonValue tv && tv.TryGetValue<string>(out var tr)) parts.Add("ref:" + tr);
                if (req["operation"] is JsonObject opj &&
                    opj["action"] is JsonValue oav && oav.TryGetValue<string>(out var oa)) parts.Add("op:" + oa);
            }
        }
        catch { /* target derivation must never break recording */ }
        return Truncate(string.Join(" ", parts), MaxTargetChars);
    }

    /// <summary>For links --refs, the created range is worth recording
    /// (names only — the URLs stay in the ref store). Anything else
    /// gets no note on success.</summary>
    public static string? DeriveNote(string action, JsonObject req, JsonNode? data)
    {
        if (action == "links" && data is JsonObject d &&
            d["refsStored"] is JsonValue sv && sv.TryGetValue<int>(out var n) && n > 0)
        {
            string first = d["refsFirst"] is JsonValue fv && fv.TryGetValue<string>(out var f) ? f : "?";
            string last = d["refsLast"] is JsonValue lv && lv.TryGetValue<string>(out var l) ? l : "?";
            return Truncate($"refs {first}..{last} ({n} stored)", MaxNoteChars);
        }
        return null;
    }

    /// <summary>Query: filter by seq (strictly after), action and/or
    /// operationId, then keep the most recent `limit` matches in
    /// ascending seq order.</summary>
    public static List<Entry> Filter(IEnumerable<Entry> entries, long? sinceSeq,
        string? action, string? operationId, int limit)
    {
        if (limit < 1) limit = DefaultLimit;
        if (limit > MaxLimit) limit = MaxLimit;
        var q = entries
            .Where(e => sinceSeq == null || e.Seq > sinceSeq.Value)
            .Where(e => action == null || e.Action == action)
            .Where(e => operationId == null || e.OperationId == operationId)
            .OrderBy(e => e.Seq)
            .ToList();
        if (q.Count > limit) q.RemoveRange(0, q.Count - limit);
        return q;
    }

    public static JsonObject ToJson(Entry e)
    {
        var o = new JsonObject
        {
            ["seq"] = e.Seq,
            ["ts"] = e.Ts,
            ["action"] = e.Action,
            ["result"] = e.Result,
            ["executed"] = e.Executed,
        };
        if (e.OperationId != null) o["operationId"] = e.OperationId;
        if (e.Target.Length > 0) o["target"] = e.Target;
        if (e.Code != null) o["code"] = e.Code;
        if (e.EvidenceId != null) o["evidenceId"] = e.EvidenceId;
        if (e.Ref != null) o["ref"] = e.Ref;
        if (e.Note != null) o["note"] = e.Note;
        return o;
    }

    /// <summary>Tolerant reader for the persisted JSONL: a line missing
    /// its essentials is skipped (null), optional fields default.</summary>
    public static Entry? FromJson(JsonObject o)
    {
        try
        {
            if (o["seq"] is not JsonValue sv || !sv.TryGetValue<long>(out var seq)) return null;
            if (o["ts"] is not JsonValue tv || !tv.TryGetValue<string>(out var ts)) return null;
            if (o["action"] is not JsonValue av || !av.TryGetValue<string>(out var action)) return null;
            if (o["result"] is not JsonValue rv || !rv.TryGetValue<string>(out var result)) return null;
            string? Str(string k) => o[k] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
            bool executed = o["executed"] is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
            return new Entry(seq, ts, action, Str("operationId"), Str("target") ?? "", result,
                Str("code"), executed, Str("evidenceId"), Str("ref"), Str("note"));
        }
        catch { return null; }
    }

    public static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
