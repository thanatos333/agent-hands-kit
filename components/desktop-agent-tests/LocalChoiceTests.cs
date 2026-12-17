using DesktopAgent;
using System.Text.Json.Nodes;

internal static class LocalChoiceTests
{
    internal static void Run(Action<string,bool> check)
    {
        static LocalChoice Parse(string json, bool acting = true) =>
            new(JsonNode.Parse(json)!.AsObject(), acting);
        var branches = Parse("""
            {"do":"choose","cases":[
              {"when":{"window":"done"},"step":{"do":"noop"}},
              {"when":{"process":"editor"},"step":{"do":"key","chord":"ctrl+s","expect":{"windowExists":"Saved"}}}
            ]}
            """);
        int calls = 0;
        int Pick(Func<JsonObject,bool> test) => branches.Select(() => branches.FirstMatch(test), () => 100,
            _ => throw new Exception("unexpected wait"));
        check("choice first match short circuits", Pick(_ => { calls++; return true; }) == 0 && calls == 1);
        check("choice later match", Pick(c => c.ContainsKey("process")) == 1 && branches.NeedsTarget);
        check("choice no match never defaults to input", Pick(_ => false) == -1);
        var observe = Parse("""
            {"any":[{"window":"one"},{"window":"two"}],"timeoutMs":600,"stableMs":150}
            """, false);
        long time = 0;
        int winner = observe.Select(() => observe.FirstMatch(c => (string?)c["window"] == (time < 100 ? "one" : "two")),
            () => time, ms => time += ms);
        check("choice stability resets on winner change", winner == 1 && time == 250 && !observe.NeedsTarget);
        time = 0;
        winner = observe.Select(() => time == 100 ? -1 : 0, () => time, ms => time += ms);
        check("choice stability resets on missing sample", winner == 0 && time == 350);
        time = 0;
        check("choice timeout", observe.Select(() => -1, () => time, ms => time += ms) == -1 && time == 600);
        check("choice late match rejected", observe.Select(() => 0, () => 601, _ => {}) == -1);
        bool aborted = false;
        try { Pick(_ => throw new OperationCanceledException()); }
        catch (OperationCanceledException) { aborted = true; }
        check("choice observation failure aborts", aborted);
        foreach (var invalid in new[] {
            """{}""", """{"windwo":"X"}""", """{"not":{"wrong":1}}""", """{"window":""}""",
            """{"event":{"type":"fire"}}""",
            """{"pixel":[1,2]}""", """{"pixel":[1,2,"#GGGGGG"]}""", """{"pixel":[1,2,"ff1234",256]}""",
            """{"textRect":[1,2,3,4]}""", """{"regionDominant":[1,2,3,4,"ff0000",0,1.1]}"""
        })
        {
            bool rejected = false;
            try { Parse("{\"any\":[{\"window\":\"OK\"}," + invalid + "]}", false); }
            catch (ArgumentException) { rejected = true; }
            check("choice rejects "+invalid, rejected);
        }
        foreach (var step in new[] {
            """{"do":"choose"}""", """{"do":"keydown","key":"a"}""", """{"do":"key","chord":"a","hwnd":1}""",
            """{"do":"click","x":1,"y":2}""", """{"do":"hold","key":"a","ms":0}""",
            """{"do":"type","text":"a","expect":{"typo":true}}"""
        })
        {
            bool rejected = false;
            try { Parse("{\"cases\":[{\"when\":{\"window\":\"A\"},\"step\":{\"do\":\"noop\"}}," +
                "{\"when\":{\"window\":\"B\"},\"step\":" + step + "}]}"); }
            catch (ArgumentException) { rejected = true; }
            check("choice validates unused action "+step, rejected);
        }
    }
}
