// Offline unit tests for desktop-agent pure logic. Prints PASS/FAIL per check; last line UNITTESTS_OK | UNITTESTS_FAILED n.
using DesktopAgent;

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

Console.WriteLine($"{passed} passed, {failed} failed");
Console.WriteLine(failed == 0 ? "UNITTESTS_OK" : $"UNITTESTS_FAILED {failed}");
return failed == 0 ? 0 : 1;
