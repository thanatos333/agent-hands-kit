using System.Text.Json.Nodes;

namespace DesktopAgent;

/// <summary>Learning-and-adjustment v1 (CEREBELLUM-LEARN §6): recovery
/// factor classification over journal entries. Before anything is
/// auto-tuned, the journal must be able to say WHAT made a failed
/// operation recover — otherwise tuning optimises blind. An EPISODE is
/// one step (ctx trial + step) inside one procedure run: it opens at
/// the first attempt that did not succeed and closes at the next
/// success of the SAME action in the same trial (an intervening
/// observation or a different action under the same step is an
/// intervention, never the recovery itself). The factor is read off ONLY from
/// what the journal itself records between the failure and the
/// success:
///
///   time-only             — nothing intervened but the retry itself:
///                           the same check simply came true later.
///   research-same-target  — a fresh observation (snapshot / links, or
///                           a verify of another step) intervened and
///                           the success hit the SAME target label as
///                           the failure: re-searching found it.
///   env-change            — the environment class changed (the
///                           success ran under a different ctx env
///                           than the failure, or an intervening entry
///                           ran under a different env, or a launch
///                           intervened): the world had to change.
///   unresolved            — no success for the step exists in the
///                           trial (yet). `closed` says whether the
///                           trial recorded a terminal entry after
///                           the failure, i.e. the run is over.
///   unclassified          — several intervention kinds overlap, or
///                           the re-search landed on a DIFFERENT
///                           target: the record cannot attribute the
///                           recovery to one method, so it does not.
///
/// Discipline (from the source design): pre-execution refusals
/// (result "error", not executed — BAD_ARGUMENT and friends) never
/// open an episode; they are rejections, not failed attempts. Entries
/// without trial/step context cannot form episodes at all; Summarize
/// counts their failures separately instead of guessing. Failure and
/// unknown entries are never dropped from the counts, so a success
/// rate cannot be inflated by reclassifying hard cases away.
/// Pure logic over JournalCore.Entry lists; unit-tested offline.</summary>
internal static class RecoveryCore
{
    public sealed record Episode(string Trial, string Step, long FailSeq, long? SuccessSeq,
        string Factor, bool Closed, int FailCount, long? RecoveryMs);

    public static readonly string[] Factors =
        { "time-only", "research-same-target", "env-change", "unresolved", "unclassified" };

    private static readonly HashSet<string> ObservationActions = new(StringComparer.Ordinal)
        { "snapshot", "links" };

    private static bool IsAttemptFailure(JournalCore.Entry e) =>
        // A transaction's write-ahead marker (TXN_STARTED) is not an
        // attempt: the design rule is that a transaction's opening
        // unknown and its terminal entry are never two trials.
        e.Code != "TXN_STARTED" &&
        (e.Result is "fail" or "unknown" || (e.Result == "error" && e.Executed));

    private static bool IsSuccess(JournalCore.Entry e) => e.Result is "ok" or "pass";

    private static long? MsBetween(string fromTs, string toTs)
    {
        if (DateTimeOffset.TryParse(fromTs, out var a) && DateTimeOffset.TryParse(toTs, out var b))
            return (long)(b - a).TotalMilliseconds;
        return null;
    }

    public static List<Episode> Classify(IReadOnlyList<JournalCore.Entry> entries)
    {
        var ordered = entries.OrderBy(e => e.Seq).ToList();
        // Trials and their terminal markers.
        var terminalAfter = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var e in ordered)
            if (e.Trial != null && e.Terminal)
                terminalAfter[e.Trial] = Math.Max(terminalAfter.GetValueOrDefault(e.Trial, -1), e.Seq);

        var episodes = new List<Episode>();
        var groups = ordered
            .Where(e => e.Trial != null && e.Step != null)
            .GroupBy(e => (e.Trial!, e.Step!));
        foreach (var g in groups)
        {
            var steps = g.OrderBy(e => e.Seq).ToList();
            int i = 0;
            while (i < steps.Count)
            {
                if (!IsAttemptFailure(steps[i])) { i++; continue; }
                var fail = steps[i];
                int failCount = 1;
                JournalCore.Entry? success = null;
                // Only a success of the SAME action closes the episode:
                // an intervening observation (snapshot / links) or any
                // other action recorded under the same step is an
                // intervention, not the step succeeding — otherwise a
                // re-search would masquerade as the recovery itself and
                // every researched recovery would read as time-only.
                for (int j = i + 1; j < steps.Count; j++)
                {
                    if (steps[j].Action != fail.Action) continue;
                    if (IsSuccess(steps[j])) { success = steps[j]; break; }
                    if (IsAttemptFailure(steps[j])) failCount++;
                }
                bool closed = terminalAfter.TryGetValue(fail.Trial!, out var tseq) && tseq > fail.Seq;
                if (success == null)
                {
                    episodes.Add(new Episode(fail.Trial!, fail.Step!, fail.Seq, null,
                        "unresolved", closed, failCount, null));
                    break; // everything after belongs to this still-open failure
                }
                // Intervening entries: the whole trial between the
                // failure and the success (any step), in seq order.
                var between = ordered.Where(e => e.Trial == fail.Trial && e.Seq > fail.Seq && e.Seq < success.Seq).ToList();
                bool envChanged =
                    (fail.Env != null && success.Env != null && fail.Env != success.Env)
                    || between.Any(e => e.Action == "launch")
                    || (fail.Env != null && between.Any(e => e.Env != null && e.Env != fail.Env));
                bool researched = between.Any(e =>
                    ObservationActions.Contains(e.Action)
                    || (e.Action == "verify" && e.Step != fail.Step));
                bool sameTarget = fail.Target.Length > 0 && success.Target == fail.Target;
                string factor =
                    envChanged && researched ? "unclassified"
                    : envChanged ? "env-change"
                    : researched && sameTarget ? "research-same-target"
                    : researched ? "unclassified"
                    : "time-only";
                episodes.Add(new Episode(fail.Trial!, fail.Step!, fail.Seq, success.Seq,
                    factor, true, failCount, MsBetween(fail.Ts, success.Ts)));
                // Continue after the success: a later failure of the
                // same step is a new episode.
                i = steps.IndexOf(success) + 1;
            }
        }
        return episodes.OrderBy(e => e.FailSeq).ToList();
    }

    /// <summary>Aggregate view for `journal --recovery`: factor counts,
    /// the episode list (capped in the response; counts are always
    /// complete), and the context bookkeeping — how many entries the
    /// journal holds, how many carry trial context at all, and how
    /// many failures could not be classified for lack of context.</summary>
    public static JsonObject Summarize(IReadOnlyList<JournalCore.Entry> entries)
    {
        var episodes = Classify(entries);
        var counts = new JsonObject();
        foreach (var f in Factors) counts[f] = episodes.Count(e => e.Factor == f);
        int withContext = entries.Count(e => e.Trial != null && e.Step != null);
        int contextlessFailures = entries.Count(e =>
            (e.Trial == null || e.Step == null) && IsAttemptFailure(e));
        var arr = new JsonArray();
        foreach (var ep in episodes.Take(200))
        {
            var o = new JsonObject
            {
                ["trial"] = ep.Trial, ["step"] = ep.Step, ["factor"] = ep.Factor,
                ["failSeq"] = ep.FailSeq, ["failCount"] = ep.FailCount, ["closed"] = ep.Closed,
            };
            if (ep.SuccessSeq != null) o["successSeq"] = ep.SuccessSeq.Value;
            if (ep.RecoveryMs != null) o["recoveryMs"] = ep.RecoveryMs.Value;
            arr.Add(o);
        }
        return new JsonObject
        {
            ["episodes"] = arr,
            ["episodeCount"] = episodes.Count,
            ["counts"] = counts,
            ["entries"] = entries.Count,
            ["entriesWithContext"] = withContext,
            ["contextlessFailures"] = contextlessFailures,
            ["note"] = "Recovery factors are classified from the journal alone: time-only = the retry succeeded with no recorded intervention; research-same-target = a fresh observation intervened and the success hit the same target; env-change = the environment class changed first; unresolved = no success recorded for the step (closed = the trial left a terminal entry); unclassified = overlapping interventions or a different target — the record does not attribute those. Failures without ctx trial/step cannot form episodes and are counted as contextlessFailures, never silently dropped.",
        };
    }
}
