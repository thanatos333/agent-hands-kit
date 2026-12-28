// Offline unit tests for desktop-agent pure logic. Prints PASS/FAIL per check; last line UNITTESTS_OK | UNITTESTS_FAILED n.
using DesktopAgent;
using System.Text.Json.Nodes;

int failed = 0, passed = 0;
void Check(string name, bool cond, string info = "")
{
    if (cond) passed++; else failed++;
    Console.WriteLine((cond ? "PASS " : "FAIL ") + name + (info.Length > 0 ? $"  [{info}]" : ""));
}
string Show((int dx, int dy)[] p) => string.Join(" ", p.Select(q => $"{q.dx},{q.dy}"));

// --- RelMove.Split
{
    var p = RelMove.Split(100, -40, 1);
    Check("split steps=1 is the whole move (1.7.0 behaviour)", p.Length == 1 && p[0] == (100, -40), Show(p));

    p = RelMove.Split(100, 0, 4);
    Check("split even division", p.All(q => q == (25, 0)), Show(p));

    p = RelMove.Split(10, 7, 3);
    Check("split sums exactly (10,7)/3", p.Sum(q => q.dx) == 10 && p.Sum(q => q.dy) == 7, Show(p));
    Check("split parts within 1 of the mean", p.All(q => Math.Abs(q.dx - 10 / 3.0) < 1 && Math.Abs(q.dy - 7 / 3.0) < 1), Show(p));

    var pos = RelMove.Split(250, 33, 7);
    var neg = RelMove.Split(-250, -33, 7);
    Check("split negative mirrors positive", pos.Zip(neg).All(z => z.First.dx == -z.Second.dx && z.First.dy == -z.Second.dy), Show(neg));

    p = RelMove.Split(3, 0, 10);
    Check("split small move over many steps sums exactly, parts are 0 or 1", p.Sum(q => q.dx) == 3 && p.All(q => q.dx is 0 or 1), Show(p));

    p = RelMove.Split(0, 0, 5);
    Check("split zero move gives zero parts", p.All(q => q == (0, 0)));

    var rnd = new Random(1234);
    bool allOk = true; string bad = "";
    for (int k = 0; k < 2000; k++)
    {
        int dx = rnd.Next(-100000, 100001), dy = rnd.Next(-100000, 100001), n = rnd.Next(1, RelMove.MaxSteps + 1);
        var r = RelMove.Split(dx, dy, n);
        long sx = r.Sum(q => (long)q.dx), sy = r.Sum(q => (long)q.dy);
        bool ok = r.Length == n && sx == dx && sy == dy
                  && r.All(q => Math.Abs(q.dx - (double)dx / n) < 1 && Math.Abs(q.dy - (double)dy / n) < 1);
        if (!ok) { allOk = false; bad = $"dx={dx} dy={dy} n={n}"; break; }
    }
    Check("split random 2000 cases: exact sum, even parts", allOk, bad);

    p = RelMove.Split(int.MaxValue, int.MinValue, 3);
    Check("split extreme values do not overflow", p.Sum(q => (long)q.dx) == int.MaxValue && p.Sum(q => (long)q.dy) == int.MinValue);

    bool threw = false;
    try { RelMove.Split(1, 1, 0); } catch (ArgumentOutOfRangeException) { threw = true; }
    Check("split steps=0 throws", threw);
}

// --- RelMove.Validate
{
    Check("validate defaults ok", RelMove.Validate(1, RelMove.DefaultIntervalMs) == null);
    Check("validate steps=20 interval=10 ok", RelMove.Validate(20, 10) == null);
    Check("validate interval 0 ok", RelMove.Validate(50, 0) == null);
    Check("validate steps 0 rejected", RelMove.Validate(0, 10)?.Contains("--steps") == true);
    Check("validate steps over max rejected", RelMove.Validate(RelMove.MaxSteps + 1, 0)?.Contains("--steps") == true);
    Check("validate negative interval rejected", RelMove.Validate(5, -1)?.Contains("--interval-ms") == true);
    Check("validate interval over max rejected", RelMove.Validate(2, RelMove.MaxIntervalMs + 1)?.Contains("--interval-ms") == true);
    Check("validate total at the limit ok", RelMove.Validate(11, 1000) == null);
    Check("validate total over the limit rejected", RelMove.Validate(12, 1000)?.Contains("ms") == true);
    Check("validate steps=1 ignores the interval budget", RelMove.Validate(1, 1000) == null);
}

// --- StepSpec.Parse (1.7.1 "step" options)
{
    JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
    var (st, sh, err) = StepSpec.Parse(J("{}"));
    Check("step defaults parse", err == null && st != null && sh != null, err ?? "");
    Check("step default shot = jpg q80 scale 0.5 inline, not saved, full screen",
        sh!.Format == "jpg" && sh.Quality == 80 && sh.Scale == 0.5 && sh.Inline && !sh.Save && sh.Rect == null && sh.Client == null && sh.Window == null);
    Check("step default settle = stable 200/1000 on the shot region",
        st!.Mode == SettleSpec.Stable && st.StableMs == 200 && st.TimeoutMs == 1000 && st.Rect == null);

    (st, _, err) = StepSpec.Parse(J("{\"settle\":false}"));
    Check("settle false = none", err == null && st!.Mode == SettleSpec.None);
    (st, _, err) = StepSpec.Parse(J("{\"settle\":true}"));
    Check("settle true = default stable", err == null && st!.Mode == SettleSpec.Stable && st.StableMs == 200);
    (st, _, err) = StepSpec.Parse(J("{\"settle\":150}"));
    Check("settle number = fixed ms", err == null && st!.Mode == SettleSpec.Fixed && st.Ms == 150);
    (st, _, err) = StepSpec.Parse(J("{\"settle\":{\"ms\":0}}"));
    Check("settle {ms:0} = fixed 0", err == null && st!.Mode == SettleSpec.Fixed && st.Ms == 0);
    (st, _, err) = StepSpec.Parse(J("{\"settle\":{\"stableMs\":100,\"timeoutMs\":500,\"rect\":[1,2,30,40]}}"));
    Check("settle stable object with rect", err == null && st!.Mode == SettleSpec.Stable && st.StableMs == 100 && st.TimeoutMs == 500 && st.Rect!.SequenceEqual(new[] { 1, 2, 30, 40 }), err ?? "");
    (st, _, err) = StepSpec.Parse(J("{\"settle\":{\"rect\":\"5,6,7,8\"}}"));
    Check("settle rect as string, default times", err == null && st!.Rect!.SequenceEqual(new[] { 5, 6, 7, 8 }) && st.StableMs == 200, err ?? "");

    string? E(string json) => StepSpec.Parse(J(json)).error;
    Check("settle fixed over 10000 rejected", E("{\"settle\":10001}")?.Contains("0-10000") == true);
    Check("settle fixed negative rejected", E("{\"settle\":{\"ms\":-1}}")?.Contains("settle.ms") == true);
    Check("settle ms + stableMs together rejected", E("{\"settle\":{\"ms\":50,\"stableMs\":100}}") != null);
    Check("settle stableMs below 50 rejected", E("{\"settle\":{\"stableMs\":10}}")?.Contains("stableMs") == true);
    Check("settle timeoutMs over 30000 rejected", E("{\"settle\":{\"timeoutMs\":40000}}")?.Contains("timeoutMs") == true);
    Check("settle string rejected", E("{\"settle\":\"soon\"}") != null);
    Check("settle two regions rejected", E("{\"settle\":{\"rect\":[0,0,5,5],\"client\":\"x\"}}")?.Contains("only one") == true);

    (_, sh, err) = StepSpec.Parse(J("{\"shot\":{\"client\":\"Notepad\",\"format\":\"PNG\",\"quality\":95,\"scale\":1,\"save\":true}}"));
    Check("shot options parse", err == null && sh!.Client == "Notepad" && sh.Format == "png" && sh.Quality == 95 && sh.Scale == 1 && sh.Inline && sh.Save, err ?? "");
    (_, sh, err) = StepSpec.Parse(J("{\"shot\":{\"format\":\"jpeg\",\"inline\":false}}"));
    Check("shot inline false implies save, jpeg = jpg", err == null && !sh!.Inline && sh.Save && sh.Format == "jpg");
    (_, sh, err) = StepSpec.Parse(J("{\"shot\":{\"rect\":[10,20,300,200]}}"));
    Check("shot rect array", err == null && sh!.Rect!.SequenceEqual(new[] { 10, 20, 300, 200 }));
    (_, sh, err) = StepSpec.Parse(J("{\"shot\":{\"window\":12345}}"));
    Check("shot window as hwnd number", err == null && sh!.Window == "12345", err ?? "");
    Check("shot scale 0 rejected", E("{\"shot\":{\"scale\":0}}")?.Contains("scale") == true);
    Check("shot scale over 1 rejected", E("{\"shot\":{\"scale\":1.5}}")?.Contains("scale") == true);
    Check("shot quality 0 rejected", E("{\"shot\":{\"quality\":0}}")?.Contains("quality") == true);
    Check("shot quality 101 rejected", E("{\"shot\":{\"quality\":101}}")?.Contains("quality") == true);
    Check("shot format gif rejected", E("{\"shot\":{\"format\":\"gif\"}}")?.Contains("format") == true);
    Check("shot rect with 3 numbers rejected", E("{\"shot\":{\"rect\":[1,2,3]}}")?.Contains("rect") == true);
    Check("shot rect zero width rejected", E("{\"shot\":{\"rect\":\"0,0,0,10\"}}")?.Contains("rect") == true);
    Check("shot inline false + save false rejected", E("{\"shot\":{\"inline\":false,\"save\":false}}")?.Contains("nothing") == true);
    Check("shot not an object rejected", E("{\"shot\":\"full\"}") != null);
    Check("shot rect + client rejected", E("{\"shot\":{\"rect\":[0,0,5,5],\"client\":\"x\"}}")?.Contains("only one") == true);
}

// --- MouseStream (1.7.2)
{
    var p = MouseStream.Plan(600, 0, 4);
    Check("stream 600/4 = 150 events of 4", p.Length == 150 && p.All(q => q == (4, 0)), $"{p.Length}");
    p = MouseStream.Plan(-601, 37, 4);
    Check("stream sums exactly, no event over step", p.Sum(q => q.dx) == -601 && p.Sum(q => q.dy) == 37 && p.All(q => Math.Abs(q.dx) <= 4 && Math.Abs(q.dy) <= 4), $"{p.Length}");
    Check("stream event count = ceil(max/step)", MouseStream.EventCount(-601, 37, 4) == 151 && p.Length == 151);
    Check("stream zero move = no events", MouseStream.Plan(0, 0, 4).Length == 0);
    var rnd = new Random(77); bool ok = true; string bad = "";
    for (int k = 0; k < 2000; k++)
    {
        int dx = rnd.Next(-20000, 20001), dy = rnd.Next(-20000, 20001), st = rnd.Next(1, 200);
        if (MouseStream.EventCount(dx, dy, st) > MouseStream.MaxEvents) continue;
        var r = MouseStream.Plan(dx, dy, st);
        if (r.Sum(q => (long)q.dx) != dx || r.Sum(q => (long)q.dy) != dy || r.Any(q => Math.Abs(q.dx) > st || Math.Abs(q.dy) > st)) { ok = false; bad = $"{dx},{dy},{st}"; break; }
    }
    Check("stream random: exact sums, |part| <= step", ok, bad);
    Check("stream validate defaults ok", MouseStream.Validate(600, 0, 4, 8, "right", 50, 50) == null);
    Check("stream validate button only ok", MouseStream.Validate(0, 0, 4, 8, "left", 50, 50) == null);
    Check("stream validate nothing rejected", MouseStream.Validate(0, 0, 4, 8, "none", 50, 50)?.Contains("nothing") == true);
    Check("stream validate bad button", MouseStream.Validate(10, 0, 4, 8, "x1", 0, 0)?.Contains("--button") == true);
    Check("stream validate step 0", MouseStream.Validate(10, 0, 0, 8, "none", 0, 0)?.Contains("--step") == true);
    Check("stream validate too many events", MouseStream.Validate(100000, 0, 1, 0, "none", 0, 0)?.Contains("events") == true);
    Check("stream validate too long", MouseStream.Validate(4000, 0, 1, 10, "none", 0, 0)?.Contains("ms") == true);
    Check("stream planned ms with button", MouseStream.PlannedMs(40, 0, 4, 10, "right", 50, 60) == 9 * 10 + 110);
    Check("stream planned ms no button ignores holds", MouseStream.PlannedMs(40, 0, 4, 10, "none", 50, 60) == 90);
}
// --- InlineImage
{
    var o = new JsonObject();
    var data = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
    InlineImage.AddTo(o, data, "jpg");
    Check("inline image fields", o["mime"]!.GetValue<string>() == "image/jpeg" && o["imageBytes"]!.GetValue<int>() == 7
        && Convert.FromBase64String(o["image"]!.GetValue<string>()).SequenceEqual(data));
    var o2 = new JsonObject();
    InlineImage.AddTo(o2, data, "png", "failShotImage");
    Check("inline image with prefix", o2["failShotImageMime"]!.GetValue<string>() == "image/png" && o2["failShotImageBytes"]!.GetValue<int>() == 7 && o2["failShotImage"] != null);
    Check("mime jpeg alias", InlineImage.Mime("jpeg") == "image/jpeg" && InlineImage.Mime("png") == "image/png");
}

SnapshotDeltaTests.Run((name, ok) => Check(name, ok));
SnapshotQueryTests.Run((name, ok) => Check(name, ok));
SnapshotChangesTests.Run((name, ok) => Check(name, ok));
FreshGuardTests.Run((name, ok) => Check(name, ok));
LocalProgramTests.Run((name, ok) => Check(name, ok));
LocalChoiceTests.Run((name, ok) => Check(name, ok));
ReflexEventTests.Run((name, ok) => Check(name, ok));
ReviewFixTests.Run((name, ok) => Check(name, ok));
GoalCoreTests.Run((name, ok) => Check(name, ok));
WaitCoreTests.Run((name, ok) => Check(name, ok));
SequenceOutcomeTests.Run((name, ok) => Check(name, ok));
LinkCoreTests.Run((name, ok) => Check(name, ok));
VerifyCoreTests.Run((name, ok) => Check(name, ok));
RefCoreTests.Run((name, ok) => Check(name, ok));
JournalCoreTests.Run((name, ok) => Check(name, ok));
TransactionCoreTests.Run((name, ok) => Check(name, ok));
LearnCoreTests.Run((name, ok) => Check(name, ok));
Console.WriteLine($"{passed} passed, {failed} failed");
Console.WriteLine(failed == 0 ? "UNITTESTS_OK" : $"UNITTESTS_FAILED {failed}");
return failed == 0 ? 0 : 1;
