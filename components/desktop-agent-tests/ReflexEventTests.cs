using System.Text.Json.Nodes;
using DesktopAgent;

internal static class ReflexEventTests
{
    internal static void Run(Action<string,bool> check)
    {
        static JsonObject Parse(string raw) => JsonNode.Parse(raw)!.AsObject();
        var log = new ReflexEvents();
        var query = Parse("""
            {"since":0,"timeoutMs":0,"any":[
              {"event":{"type":"track-lost","id":"b"}},
              {"event":{"type":"outcome","result":"confirmed","of":0}},
              {"event":{"type":"outcome"}}]}
            """);
        log.Publish(new JsonObject { ["type"]="fire", ["id"]="a" });
        log.Publish(new JsonObject { ["type"]="outcome", ["result"]="confirmed", ["of"]=0L });
        log.Publish(new JsonObject { ["type"]="track-lost", ["id"]="b" });
        var hit = log.Read(query,true);
        check("event order before case order", (int?)hit["matched"] == 1 && (long?)hit["next"] == 2 &&
            (long?)hit["event"]!["seq"] == 1);
        query["since"] = 2L;
        check("event resume at first unread", (int?)log.Read(query,true)["matched"] == 0);
        query["since"] = 3L;
        var miss = log.Read(query,true);
        check("event timeout retains cursor", (bool?)miss["met"] == false && (long?)miss["next"] == 3);
        var page = log.Read(Parse("""{"limit":2}"""),false);
        check("event page bound", page["events"]!.AsArray().Count == 2 && (long?)page["next"] == 2);
        page["events"]![0]!["type"] = "edited";
        var all = log.Read(new(),false);
        check("event independent history", all["events"]!.AsArray().Count == 3 &&
            (string?)all["events"]![0]!["type"] == "fire" && (long?)all["next"] == 3);
        var empty = log.Read(Parse("""{"waitMs":5}"""), false);
        check("wait without since skips history", (bool?)empty["timedOut"] == true && (long?)empty["next"] == 3);

        using var ready = new CountdownEvent(2);
        Task<JsonObject> Reader() => Task.Run(() =>
        {
            bool first = true;
            return log.Read(Parse("""{"waitMs":2000}"""),false, () =>
            {
                if (first) { ready.Signal(); first = false; }
            });
        });
        var a = Reader();
        var b = Reader();
        if (!ready.Wait(3000)) throw new Exception("event readers did not start");
        log.Publish(new JsonObject { ["type"]="track-found" });
        check("event wakes independent readers", (long?)a.Result["events"]![0]!["seq"] == 3 &&
            (long?)b.Result["events"]![0]!["seq"] == 3);
        for (int i=0; i<4997; i++) log.Publish(new JsonObject { ["type"]="other" });
        var overflow = log.Read(Parse("""{"since":0,"limit":1}"""),false);
        check("event retention gap", (long?)overflow["dropped"] == 1000 && (long?)overflow["next"] == 1001);
        log.Publish(new JsonObject { ["type"]="track-lost", ["id"]="b" });
        query["since"] = 0L;
        var late = log.Read(query,true);
        check("event filter spans batches", (long?)late["dropped"] == 1000 && (long?)late["next"] == log.Next);
        bool cancelled = false;
        try { log.Read(query,true, () => throw new OperationCanceledException()); }
        catch (OperationCanceledException) { cancelled = true; }
        check("event stop check", cancelled);
        foreach (string invalid in new[] {
            """{"any":[{"event":{"type":"fire","idd":"a"}}]}""",
            """{"any":[{"event":{}}]}""",
            """{"any":[{"event":{"type":"fire"}},{"window":"X"}]}""",
            """{"any":[{"event":{"type":"fire"}}],"stableMs":2}""",
            """{"any":[{"event":{"type":"fire"}}],"since":99999}""",
            """{"limit":0}""", """{"waitMs":60001}"""
        })
        {
            bool rejected = false;
            var args = Parse(invalid);
            try { log.Read(args,args.ContainsKey("any")); }
            catch (ArgumentException) { rejected = true; }
            check("event invalid "+invalid,rejected);
        }
    }
}
