using DesktopAgent;
using System.Text.Json.Nodes;
using Item = DesktopAgent.SnapshotDelta.Item;
using Scope = DesktopAgent.SnapshotDelta.Scope;

// Gate 9 regression tests for the review of codex/reflex-fast-path (REVIEW.md mid 9, 11; mid 12 is in tests/reflex-tick).
internal static class ReviewFixTests
{
    internal static void Run(Action<string,bool> check)
    {
        static JsonObject Parse(string raw) => JsonNode.Parse(raw)!.AsObject();

        // --- mid 11: shadow:false / provisional:false match events that omit the flag
        var log = new ReflexEvents();
        log.Publish(new JsonObject { ["type"] = "fire", ["id"] = "a", ["det"] = "d" });              // ordinary fire: no "shadow"
        log.Publish(new JsonObject { ["type"] = "fire", ["id"] = "s", ["det"] = "d", ["shadow"] = true });
        log.Publish(new JsonObject { ["type"] = "outcome", ["result"] = "confirmed" });              // calibrated: no "provisional"
        var notShadow = log.Read(Parse("""{"since":0,"timeoutMs":0,"any":[{"event":{"type":"fire","shadow":false}}]}"""), true);
        check("review11 shadow:false matches an ordinary fire", (bool?)notShadow["met"] == true &&
            (string?)notShadow["event"]!["id"] == "a" && (long?)notShadow["next"] == 1);
        var shadowOnly = log.Read(Parse("""{"since":0,"timeoutMs":0,"any":[{"event":{"type":"fire","shadow":true}}]}"""), true);
        check("review11 shadow:true still needs the flag", (bool?)shadowOnly["met"] == true && (string?)shadowOnly["event"]!["id"] == "s");
        var calibrated = log.Read(Parse("""{"since":0,"timeoutMs":0,"any":[{"event":{"type":"outcome","provisional":false}}]}"""), true);
        check("review11 provisional:false matches a calibrated outcome", (bool?)calibrated["met"] == true);
        var provisional = log.Read(Parse("""{"since":0,"timeoutMs":0,"any":[{"event":{"type":"outcome","provisional":true}}]}"""), true);
        check("review11 provisional:true does not match a calibrated outcome", (bool?)provisional["met"] == false);

        // --- mid 9: a revision kept from an earlier server process never matches this one's baseline
        Item Node(int parent, string name) => new(parent, "", new JsonObject { ["t"] = parent < 0 ? "Window" : "Edit", ["n"] = name, ["aid"] = "" });
        var key = new Scope("a", "42", 10, 300, "");
        var oldServer = new SnapshotDelta();
        var oldTree = oldServer.Apply(key, "p", [Node(-1, "Doc"), Node(0, "old title")], false, false, out _);
        Thread.Sleep(5);
        var newServer = new SnapshotDelta();                         // the server restarted
        var missed = newServer.Apply(key, "p", [Node(-1, "Doc"), Node(0, "new title")], false, false, out _); // full answer the client lost
        var retry = newServer.Apply(key, "p", [Node(-1, "Doc"), Node(0, "new title")], false, false, out _,
            (long?)oldTree["revision"], waiting: true);
        check("review9 revisions differ across server processes", (long?)oldTree["revision"] != (long?)missed["revision"]);
        check("review9 stale since after restart gets a full tree", (string?)retry["mode"] == "full" &&
            retry["elements"]!.AsArray().Count == 2);
    }
}
