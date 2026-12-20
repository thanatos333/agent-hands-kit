using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>The file-backed side of the journal (Phase 2, proposal 7):
/// entries are appended as JSONL under the server's base dir and loaded
/// back at first use, so the record — and with it the operationId
/// duplicate guard — survives a server restart. Recording is
/// best-effort by design: a journal failure must never break the
/// operation it describes, so every entry point swallows its own
/// errors (the same rule as Server.Log). Classification and querying
/// live in JournalCore.</summary>
internal static class JournalOps
{
    private static readonly HashSet<string> Excluded = new(StringComparer.Ordinal)
    {
        "", "ping", "status", "idle", "stop-server",
        "lease-acquire", "lease-release", "lease-status", "journal", "events",
    };

    private static readonly object Gate = new();
    private static List<JournalCore.Entry>? _entries;
    private static long _nextSeq = 1;

    private static string FilePath => Path.Combine(Server.BaseDir, "journal.jsonl");

    /// <summary>Whether an action is journaled at all (plumbing and
    /// read-only meta calls are not operations).</summary>
    public static bool Tracks(string action) => !Excluded.Contains(action);

    private static List<JournalCore.Entry> Entries()
    {
        if (_entries != null) return _entries;
        var list = new List<JournalCore.Entry>();
        try
        {
            if (File.Exists(FilePath))
            {
                foreach (var line in File.ReadLines(FilePath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        if (JsonNode.Parse(line) is JsonObject o && JournalCore.FromJson(o) is { } e)
                            list.Add(e);
                    }
                    catch { /* a torn last line (killed mid-append) loses only itself */ }
                }
            }
        }
        catch { /* an unreadable journal starts empty rather than breaking the server */ }
        list.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        _entries = list;
        _nextSeq = list.Count == 0 ? 1 : list[^1].Seq + 1;
        return list;
    }

    private static string Ts() => DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");

    private static string? OperationIdOf(JsonObject req) =>
        req["operationId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? RefOf(JsonObject req) =>
        req["ref"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Assign the seq here, inside the lock and only after
    /// Entries() has loaded the persisted file (loading sets _nextSeq
    /// from the file's maximum — assigning before the first load would
    /// hand out seq 1 twice).</summary>
    private static long AppendLocked(JournalCore.Entry e)
    {
        var list = Entries();
        e = e with { Seq = _nextSeq++ };
        list.Add(e);
        try
        {
            Directory.CreateDirectory(Server.BaseDir);
            File.AppendAllText(FilePath, JournalCore.ToJson(e).ToJsonString() + Environment.NewLine);
        }
        catch { /* best-effort: see class summary */ }
        return e.Seq;
    }

    /// <summary>Phase 3 (transaction): the write-ahead marker, appended
    /// after the preconditions pass and BEFORE the operation is
    /// dispatched. It is recorded as unknown + executed on purpose: if
    /// the process dies before the transaction's final entry exists,
    /// this marker is what a resubmission collides with, so the
    /// operation is never silently run twice (see
    /// JournalCore.FindBlocker for how a concluding pre-execution
    /// error supersedes it). Returns the assigned seq (0 if the
    /// append failed — recording stays best-effort).</summary>
    public static long RecordTransactionStarted(string operationId, string target,
        string operationAction, string? evidenceId, string? targetRef)
    {
        try
        {
            lock (Gate)
            {
                return AppendLocked(new JournalCore.Entry(0, Ts(), "transaction", operationId,
                    target, "unknown", "TXN_STARTED", true, evidenceId, targetRef,
                    JournalCore.Truncate(
                        $"operation '{operationAction}' dispatched; outcome not yet recorded — if no final entry follows, the outcome is unknown and resending is refused",
                        JournalCore.MaxNoteChars)));
            }
        }
        catch { return 0; /* best-effort */ }
    }

    public static void RecordSuccess(string action, JsonObject req, JsonNode? data, long? elapsedMs = null)
    {
        if (!Tracks(action)) return;
        try
        {
            var (result, evidenceId) = JournalCore.ClassifySuccess(action, data);
            var ctx = JournalCore.CtxOf(req);
            // Learning context: the caller's ctx wins; for verify, the
            // run registry fills in the strategy actually used (the
            // request alone cannot prove which interval history picked).
            string? applied = ctx.Applied;
            string? env = ctx.Env;
            if (action == "verify")
            {
                VerifyOps.RunInfo? run = evidenceId != null ? VerifyOps.TryRunInfo(evidenceId) : null;
                applied ??= run?.Applied ?? "reobs:current/250";
                env ??= run?.Env;
            }
            lock (Gate)
            {
                AppendLocked(new JournalCore.Entry(0, Ts(), action, OperationIdOf(req),
                    JournalCore.DeriveTarget(req, data), result, null, true, evidenceId,
                    RefOf(req), JournalCore.DeriveNote(action, req, data),
                    ctx.Proc, ctx.Step, ctx.Trial, env, applied,
                    elapsedMs, JournalCore.DeriveReason(action, data), ctx.Terminal));
            }
        }
        catch { /* best-effort */ }
    }

    public static void RecordFailure(string action, JsonObject? req, Exception ex, long? elapsedMs = null)
    {
        if (!Tracks(action)) return;
        try
        {
            string? code = (ex as AgentError)?.Code;
            var (result, executed) = JournalCore.ClassifyFailure(code, ex.Message);
            var ctx = req != null ? JournalCore.CtxOf(req) : new JournalCore.Ctx(null, null, null, null, null, false);
            lock (Gate)
            {
                AppendLocked(new JournalCore.Entry(0, Ts(), action,
                    req != null ? OperationIdOf(req) : null,
                    req != null ? JournalCore.DeriveTarget(req, null) : "",
                    result, code, executed, null,
                    req != null ? RefOf(req) : null,
                    JournalCore.Truncate(ex.Message, JournalCore.MaxNoteChars),
                    ctx.Proc, ctx.Step, ctx.Trial, ctx.Env, ctx.Applied,
                    elapsedMs, code, ctx.Terminal));
            }
        }
        catch { /* best-effort */ }
    }

    /// <summary>The history strategy's samples: elapsed times of past
    /// verify calls that PASSED after needing real time (an instant
    /// pass teaches nothing about re-observation timing, so the
    /// floor is 250 ms — the standing re-check period). When an
    /// environment class is given and has at least 5 samples of its
    /// own, only those are used; otherwise all verify samples are
    /// (a new environment starts from the global evidence, not from
    /// nothing).</summary>
    public static List<long> VerifyPassSamples(string? env)
    {
        lock (Gate)
        {
            var all = Entries()
                .Where(e => e.Action == "verify" && e.Result == "pass" &&
                            e.ElapsedMs is > 250)
                .Select(e => (e.Env, Elapsed: e.ElapsedMs!.Value))
                .ToList();
            if (env != null)
            {
                var own = all.Where(x => x.Env == env).Select(x => x.Elapsed).TakeLast(200).ToList();
                if (own.Count >= 5) return own;
            }
            return all.Select(x => x.Elapsed).TakeLast(200).ToList();
        }
    }

    /// <summary>The duplicate guard: the earliest journal entry that
    /// proves this operationId may already have taken effect.</summary>
    public static JournalCore.Entry? FindBlocker(string operationId)
    {
        lock (Gate) return JournalCore.FindBlocker(Entries(), operationId);
    }

    public static JsonObject Query(JsonObject req)
    {
        long? since = req["sinceSeq"] is JsonValue sv && sv.TryGetValue<long>(out var s) ? s : null;
        string? forAction = req["forAction"] is JsonValue av && av.TryGetValue<string>(out var a) ? a : null;
        string? opId = req["operationId"] is JsonValue ov && ov.TryGetValue<string>(out var op) ? op : null;
        int limit = req["limit"] is JsonValue lv && lv.TryGetValue<int>(out var l) ? l : JournalCore.DefaultLimit;
        bool recovery = req["recovery"] is JsonValue rv2 && rv2.TryGetValue<bool>(out var rb) && rb;
        lock (Gate)
        {
            var all = Entries();
            if (recovery)
            {
                var summary = RecoveryCore.Summarize(all);
                summary["total"] = all.Count;
                summary["lastSeq"] = all.Count == 0 ? 0 : all[^1].Seq;
                return summary;
            }
            var filtered = JournalCore.Filter(all, since, forAction, opId, limit);
            var arr = new JsonArray();
            foreach (var e in filtered) arr.Add(JournalCore.ToJson(e));
            return new JsonObject
            {
                ["entries"] = arr,
                ["count"] = filtered.Count,
                ["total"] = all.Count,
                ["lastSeq"] = all.Count == 0 ? 0 : all[^1].Seq,
                ["note"] = "The server's own record of operations and results. An operationId with a blocking entry (ok/pass/fail/unknown) is refused as DUPLICATE_OPERATION when sent again.",
            };
        }
    }
}
