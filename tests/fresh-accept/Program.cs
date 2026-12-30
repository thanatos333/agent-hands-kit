// Speed-adopt item 1 acceptance: induced screen changes vs guarded DXGI captures.
// Usage: FreshAccept <trials=200> <flush|noflush> <dxgi-guarded|gdi> <dxgiWaitMs=0> [port=8795] [tokenPath] [outDir]
// Run it against a TEST instance (DESKTOP_AGENT_PORT/DESKTOP_AGENT_DIR), never the installed 8791 one.
// It shows a 200x100 topmost, non-activating window at (40,320) for the duration (it never takes focus).
// The inducing side paints a unique colour pair, waits for DWM to compose (DwmFlush),
// records the QPC, then asks for a capture. A returned image showing any OTHER (older)
// index is a stale image. Both sides' times and colours are logged per trial.
using System.Diagnostics;
using System.Drawing;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class P
{
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    sealed class Probe : Form
    {
        public Panel L = new() { Dock = DockStyle.Left, Width = 100 }, R = new() { Dock = DockStyle.Fill };
        public Probe()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.Manual; Location = new Point(40, 320); Size = new Size(200, 100);
            Controls.Add(R); Controls.Add(L);
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x8; return c; } } // NOACTIVATE|TOOLWINDOW|TOPMOST
    }

    static Color Left(int i) => Color.FromArgb(40 + (i * 53) % 200, 40 + (i * 97) % 200, 60 + (i * 31) % 180);
    static Color Right(int i) => Color.FromArgb(255 - Left(i).R, 255 - Left(i).G, 255 - Left(i).B);
    static int Close(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    static int Main(string[] args)
    {
        int n = args.Length > 0 ? int.Parse(args[0]) : 200;
        bool flush = !(args.Length > 1 && args[1] == "noflush");
        string backend = args.Length > 2 ? args[2] : "dxgi-guarded";
        int waitMs = args.Length > 3 ? int.Parse(args[3]) : 0;
        int port = args.Length > 4 ? int.Parse(args[4]) : 8795;
        string tokenPath = args.Length > 5 ? args[5] : Path.Combine(Environment.GetEnvironmentVariable("DESKTOP_AGENT_DIR") ?? ".", "token.txt");
        string outDir = args.Length > 6 ? args[6] : ".";
        string token = File.ReadAllText(tokenPath).Trim();
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add("X-Token", token);
        Probe form = null; var ready = new ManualResetEventSlim();
        var ui = new Thread(() => { form = new Probe(); form.Shown += (_, _) => ready.Set(); Application.Run(form); });
        ui.SetApartmentState(ApartmentState.STA); ui.Start(); ready.Wait();
        long fg0 = GetForegroundWindow();
        Thread.Sleep(300);
        var rows = new List<string>();
        int stale = 0, unknown = 0, dxgi = 0, gdi = 0, presentBeforePaint = 0;
        var reasons = new Dictionary<string, int>();
        var lat = new List<double>();
        long freq = Stopwatch.Frequency;
        long prevPaint = 0;
        for (int i = 1; i <= n; i++)
        {
            form.Invoke(() => { form.L.BackColor = Left(i); form.R.BackColor = Right(i); form.L.Refresh(); form.R.Refresh(); });
            if (flush) DwmFlush();
            long paintQpc = Stopwatch.GetTimestamp();
            var p = form.Location;
            var body = new JsonObject { ["action"] = "screenshot", ["rect"] = new JsonArray(p.X + 10, p.Y + 10, 180, 80),
                ["format"] = "png", ["inline"] = true, ["save"] = false, ["backend"] = backend, ["afterChange"] = true, ["dxgiWaitMs"] = waitMs };
            var sw = Stopwatch.StartNew();
            var resp = http.PostAsync($"http://127.0.0.1:{port}/cmd", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).Result;
            var json = JsonNode.Parse(resp.Content.ReadAsStringAsync().Result)!;
            sw.Stop(); lat.Add(sw.Elapsed.TotalMilliseconds);
            var d = json["data"]!;
            var ci = d["captureInfo"];
            string route = ci?["route"]?.ToString() ?? "gdi";
            string reason = ci?["reason"]?.ToString() ?? "";
            if (route == "dxgi") dxgi++; else { gdi++; reasons[reason] = reasons.GetValueOrDefault(reason) + 1; }
            using var bmp = new Bitmap(new MemoryStream(Convert.FromBase64String(d["image"]!.ToString())));
            Color gl = bmp.GetPixel(40, 40), gr = bmp.GetPixel(140, 40);
            int got = -1;
            if (Close(gl, Left(i)) <= 2 && Close(gr, Right(i)) <= 2) got = i;
            else for (int k = i - 1; k >= Math.Max(1, i - 400); k--)
                if (Close(gl, Left(k)) <= 2 && Close(gr, Right(k)) <= 2) { got = k; break; }
            if (got != i) { if (got > 0) stale++; else unknown++; }
            long present = ci?["presentQpc"]?.GetValue<long>() ?? 0;
            if (route == "dxgi" && present > 0 && present < prevPaint) presentBeforePaint++;
            rows.Add($"{i}\t{route}\t{reason}\t{got}\t{paintQpc}\t{ci?["requestQpc"]}\t{present}\t{ci?["acquireReturnQpc"]}\t{ci?["probeMismatch"]}\t{gl.R},{gl.G},{gl.B}\t{sw.Elapsed.TotalMilliseconds:F1}");
            prevPaint = paintQpc;
        }
        long fg1 = GetForegroundWindow();
        form.Invoke(() => form.Close());
        File.WriteAllLines(Path.Combine(outDir, $"fresh-{(flush ? "flush" : "noflush")}-{backend}-w{waitMs}.tsv"),
            new[] { "i\troute\treason\tgot\tpaintQpc\trequestQpc\tpresentQpc\tacquireReturnQpc\tprobeMismatch\tleftRGB\tms" }.Concat(rows));
        lat.Sort();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            trials = n, flush, backend, waitMs, elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator), staleOlderImage = stale, unknownImage = unknown, dxgiRoute = dxgi, gdiFallback = gdi,
            fallbackReasons = reasons, dxgiPresentBeforePreviousPaint = presentBeforePaint,
            latencyMs = new { p50 = lat[lat.Count / 2], p95 = lat[(int)(lat.Count * 0.95)], max = lat[^1] },
            foregroundUnchanged = fg0 == fg1,
        }));
        return 0;
    }
}
