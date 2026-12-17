using DesktopAgent;
using System.Text.Json.Nodes;
using Item = DesktopAgent.SnapshotDelta.Item;
using Scope = DesktopAgent.SnapshotDelta.Scope;

internal static class SnapshotDeltaTests
{
    internal static void Run(Action<string,bool> check)
    {
        var store = new SnapshotDelta();
        var key = new Scope("a","42",10,300,"");
        Item Node(int parent, string name, string runtime = "", string aid = "") =>
            new(parent, runtime, new JsonObject { ["t"] = parent < 0 ? "Window" : "Edit",
                ["n"] = name, ["aid"] = aid, ["r"] = new JsonArray(1,2,30,40) });
        var root = Node(-1, "Document");
        var input = Node(0, "Title", "a", "title");
        var label = Node(0, "Status", "b");
        Item[] initial = [root, input, label];
        JsonObject Read(Item[] rows, Scope? scope = null, bool reset = false, bool cut = false, string instance = "p") =>
            store.Apply(scope ?? key, instance, rows, cut, reset, out _);
        static bool Full(JsonObject data) => (string?)data["mode"] == "full";
        static int Count(JsonObject data, string field) => data[field]!.AsArray().Count;
        var first = Read(initial);
        string Id(int i) => first["elements"]![i]!["id"]!.GetValue<string>();
        check("delta initial full tree", Full(first) && Count(first,"elements") == 3 &&
            (string?)first["elements"]![1]!["p"] == Id(0));
        var idle = Read(initial);
        check("delta unchanged and revision", !Full(idle) && (long?)idle["base"] == (long?)first["revision"] &&
            Count(idle,"added")+Count(idle,"changed")+Count(idle,"removed") == 0);
        var renamed = Node(0,"Renamed","new-runtime","title");
        var changes = Read([Node(-1,"Edited"), renamed, Node(0,"Other","c")]);
        check("delta stable title and aid", Count(changes,"changed") == 2 &&
            (string?)changes["changed"]![0]!["id"] == Id(0) && (string?)changes["changed"]![1]!["id"] == Id(1));
        check("delta add and remove", Count(changes,"added") == 1 && Count(changes,"removed") == 1 &&
            (string?)changes["removed"]![0] == Id(2) && (string?)changes["added"]![0]!["id"] != Id(2));
        foreach (var other in new[] { key with { Session="b" }, key with { Window="43" },
            key with { Region="0,0,10,10" }, key with { Depth=3 }, key with { Max=10 } })
            check("delta scoped "+other, Full(Read(initial,other)) && !Full(Read(initial,other)));
        check("delta scopes preserve prior", Count(Read([Node(-1,"Edited"),renamed,Node(0,"Other","c")]),"changed") == 0);
        check("delta reset", Full(Read(initial,reset:true)) && !Full(Read(initial)));
        check("delta incomplete never reports removals", Full(Read([root],cut:true)) && Full(Read(initial)));
        Read(initial,cut:true);
        var limited = Read(initial,cut:true);
        check("delta stable capped view", !Full(limited) && (bool?)limited["truncated"] == true &&
            Count(limited,"changed") == 0 && Full(Read([root,label],cut:true)));
        Read(initial);
        check("delta window instance replaced", Full(Read(initial,instance:"new process")));
        var prior = Read([root, Node(0,"same","r1","dup"), Node(0,"same","r2","dup")]);
        var moved = Read([root, Node(0,"same","r3","dup"), Node(0,"same","r2","dup"), Node(0,"changed","r1","dup")]);
        check("delta repeated aid insertion and reorder", Count(moved,"added") == 1 &&
            Count(moved,"changed") == 1 && Count(moved,"removed") == 0 &&
            (string?)moved["changed"]![0]!["id"] == (string?)prior["elements"]![1]!["id"]);
        var on = Node(0,"Status","b");
        on.Fields["sel"] = 1;
        on.Fields["foc"] = 1;
        Read([root,on],reset:true);
        var off = Read([root,label]);
        check("delta replacement clears omitted fields", Count(off,"changed") == 1 &&
            off["changed"]![0]!["sel"] == null && off["changed"]![0]!["foc"] == null);
        foreach (var field in new[] { "r","val","tog","en","off","pat","expand","range" })
        {
            var changed = Node(0,"Status","b");
            changed.Fields[field] = field == "r" ? new JsonArray(2,2,30,40) : JsonValue.Create("x");
            check("delta field "+field, Count(Read([root,changed]),"changed") == 1);
            Read([root,label]);
        }
        check("delta long value beyond preview", Count(Read([root,label with {LongValue="digest"}]),"changed") == 1);
        Read([root,Node(0,"a"),Node(0,"a")],reset:true);
        var fallback = Read([root,Node(0,"new"),Node(0,"a"),Node(0,"a")]);
        check("delta anonymous siblings", Count(fallback,"added") == 1 && Count(fallback,"removed") == 0);
        var repeated = Read([root,Node(0,"A","shared"),Node(0,"B","shared")],reset:true);
        var inserted = Read([root,Node(0,"C","shared"),Node(0,"B","shared"),Node(0,"A","shared")]);
        check("delta repeated runtime preserves labels", Count(inserted,"added") == 1 &&
            Count(inserted,"changed") == 0 && Count(inserted,"removed") == 0);
        var selected = Node(0,"A","shared");
        selected.Fields["sel"] = 1;
        var updated = Read([root,Node(0,"C","shared"),Node(0,"B","shared"),selected]);
        check("delta state-only change after reorder", Count(updated,"changed") == 1 &&
            (string?)updated["changed"]![0]!["id"] == (string?)repeated["elements"]![1]!["id"]);
        var tree = Read([root,Node(0,"group","parent"),Node(1,"child","kid")],reset:true);
        var shifted = Read([root,Node(0,"new","new"),Node(0,"group","parent"),Node(2,"child","kid")]);
        var edited = Read([root,Node(0,"group","parent"),Node(1,"edit","kid")]);
        check("delta remembers shifted parent index", Count(shifted,"added") == 1 &&
            Count(shifted,"changed") == 0 && Count(edited,"removed") == 1 &&
            (string?)edited["changed"]![0]!["id"] == (string?)tree["elements"]![2]!["id"]);
        for (int i = 0; i < 16; i++) Read(initial, key with { Session="other"+i });
        check("delta bounded eviction", Full(Read(initial)));

        var wait = new SnapshotWait(1000);
        JsonObject Poll(Item[] items, long? since = null) =>
            store.Apply(key, "p", items, false, false, out _, since, waiting:true);
        var start = Read(initial,reset:true);
        long revision = start["revision"]!.GetValue<long>();
        var empty = Poll(initial,revision);
        wait.Observe(empty, 10);
        check("wait pins revision on first idle poll", wait.Base == revision && wait.DelayMs == 50 &&
            (long?)empty["revision"] == revision);
        wait.Observe(Poll(initial,wait.Base), 80);
        check("wait backs off", wait.DelayMs == 100);
        wait.Observe(Poll(initial,wait.Base), 990);
        check("wait caps remaining delay", wait.DelayMs == 10);
        var timeout = Poll(initial,wait.Base);
        wait.Observe(timeout, 1000);
        check("wait timeout safe retry", wait.DelayMs == 0 && (bool?)timeout["timedOut"] == true &&
            (long?)timeout["revision"] == revision);
        var signal = Poll([root,input],revision);
        wait.Observe(signal, 210);
        check("wait publishes changes from original base", Count(signal,"removed") == 1 &&
            (long?)signal["base"] == revision && (long?)signal["revision"] == revision+1 &&
            wait.DelayMs == 0 && signal["timedOut"] == null);
        var recovery = Poll([root,input],revision);
        wait.Observe(recovery, 10);
        check("wait stale revision returns full immediately", Full(recovery) &&
            Count(recovery,"elements") == 2 && wait.DelayMs == 0 && recovery["timedOut"] == null);
        var stale = store.Apply(key, "p", initial, false, false, out _, revision);
        check("delta stale revision without wait", Full(stale) && Count(stale,"elements") == 3);
        var fresh = store.Apply(key, "p", initial, false, false, out _, (long?)stale["revision"]);
        check("delta current revision preserves ordinary behavior", !Full(fresh) &&
            (long?)fresh["revision"] != (long?)fresh["base"]);
    }
}
