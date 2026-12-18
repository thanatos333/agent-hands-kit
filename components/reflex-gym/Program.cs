using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace ReflexGym;

/// <summary>
/// Reflex Gym: a deterministic test fixture for the kit's reflexes (desktop-agent watch/detector).
/// It reproduces, without a game, what made a real-time task hard for a model loop:
/// - a figure with inertia (W/A/S/D), so it keeps moving after a key is released;
/// - a door whose prompt "[E] Enter" is on screen only while the figure is close to it (often well under a second);
/// - entering works only if the figure has (nearly) stopped when E is pressed;
/// - a sign elsewhere with a look-alike prompt "[E] Examine" in the same color and place;
/// - a HUD indicator that turns green ("INSIDE") after entering: the success signal to verify with a detector;
/// - optional window moves (--move-window) to test window-anchored detectors.
/// Every attempt and the result are appended as JSON lines to %LOCALAPPDATA%\reflex-gym\results.jsonl (or --log).
/// Keys: W/A/S/D move, E use, F5 new round (same seed sequence), Esc quit.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var opt = Options.Parse(args);
        Application.Run(new GymForm(opt));
    }
}

internal sealed class Options
{
    public int Seed = 1;
    public int MoveWindowSec;          // 0 = never move
    public string Log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "reflex-gym", "results.jsonl");
    public double MaxEnterSpeed = 20;  // px/s
    public double Radius = 28;         // px from the door centre where the prompt shows
    public int SuccessDelayMs;         // SPEC-1 fixture: delay before the HUD shows INSIDE (the log still records the entry at once)

    public static Options Parse(string[] a)
    {
        var o = new Options();
        for (int i = 0; i < a.Length; i++)
        {
            string v = i + 1 < a.Length ? a[i + 1] : "";
            switch (a[i])
            {
                case "--seed": o.Seed = int.Parse(v); i++; break;
                case "--move-window": o.MoveWindowSec = int.Parse(v); i++; break;
                case "--log": o.Log = v; i++; break;
                case "--max-enter-speed": o.MaxEnterSpeed = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture); i++; break;
                case "--radius": o.Radius = double.Parse(v, System.Globalization.CultureInfo.InvariantCulture); i++; break;
                case "--success-delay-ms": o.SuccessDelayMs = int.Parse(v); i++; break;
            }
        }
        return o;
    }
}

internal sealed class GymForm : Form
{
    private const int W = 800, H = 600;
    private readonly Options _o;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<Keys> _down = new();
    private Random _rng;
    private double _last, _roundStart, _lastMove;
    private PointF _pos, _vel, _door, _sign;
    private bool _inside;
    private double _insideAt = -1;
    private bool _hudInside;
    private int _round, _attempts;
    private string _flash = ""; private double _flashUntil;

    public GymForm(Options o)
    {
        _o = o;
        _rng = new Random(o.Seed);
        Text = "Reflex Gym";
        ClientSize = new Size(W, H);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(200, 150);
        BackColor = Color.FromArgb(58, 58, 64);
        KeyDown += (_, e) => { _down.Add(e.KeyCode); OnKey(e.KeyCode); };
        KeyUp += (_, e) => _down.Remove(e.KeyCode);
        Deactivate += (_, _) => _down.Clear();
        _timer.Tick += (_, _) => Step();
        NewRound();
        _timer.Start();
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    private void NewRound()
    {
        _round++;
        _inside = false; _insideAt = -1; _hudInside = false; _attempts = 0;
        _pos = new PointF(W / 2f, H - 90);
        _vel = PointF.Empty;
        _door = new PointF(_rng.Next(120, W - 120), _rng.Next(90, 260));
        do _sign = new PointF(_rng.Next(120, W - 120), _rng.Next(90, 360));
        while (Dist(_sign, _door) < 220);
        _roundStart = _last = Now;
        Write(new { ev = "round", round = _round, seed = _o.Seed, door = new[] { _door.X, _door.Y }, sign = new[] { _sign.X, _sign.Y } });
    }

    private void OnKey(Keys k)
    {
        if (k == Keys.Escape) Close();
        else if (k == Keys.F5) NewRound();
        else if (k == Keys.E && !_inside)
        {
            double speed = Math.Sqrt(_vel.X * _vel.X + _vel.Y * _vel.Y);
            bool near = Dist(_pos, _door) <= _o.Radius;
            _attempts++;
            string result = !near ? (Dist(_pos, _sign) <= _o.Radius ? "examined-sign" : "nothing-here")
                          : speed > _o.MaxEnterSpeed ? "too-fast" : "entered";
            Write(new { ev = "use", round = _round, t = Math.Round(Now - _roundStart, 3), result, speed = Math.Round(speed, 1), dist = Math.Round(Dist(_pos, _door), 1) });
            if (result == "entered") { _inside = true; _insideAt = Now; _vel = PointF.Empty; }
            else if (result == "examined-sign") { _flash = "An old sign."; _flashUntil = Now + 1.5; }
        }
    }

    private void Step()
    {
        double now = Now, dt = Math.Min(0.05, now - _last); _last = now;
        if (!_inside)
        {
            float ax = (_down.Contains(Keys.D) ? 1 : 0) - (_down.Contains(Keys.A) ? 1 : 0);
            float ay = (_down.Contains(Keys.S) ? 1 : 0) - (_down.Contains(Keys.W) ? 1 : 0);
            const float acc = 420f, maxV = 170f, friction = 2.2f;   // friction: the figure coasts for a while after release
            _vel.X += (float)(ax * acc * dt); _vel.Y += (float)(ay * acc * dt);
            float decay = (float)Math.Exp(-friction * dt);
            if (ax == 0) _vel.X *= decay;
            if (ay == 0) _vel.Y *= decay;
            float v = MathF.Sqrt(_vel.X * _vel.X + _vel.Y * _vel.Y);
            if (v > maxV) { _vel.X *= maxV / v; _vel.Y *= maxV / v; }
            if (v < 2 && ax == 0 && ay == 0) _vel = PointF.Empty;
            _pos.X = Math.Clamp(_pos.X + (float)(_vel.X * dt), 12, W - 12);
            _pos.Y = Math.Clamp(_pos.Y + (float)(_vel.Y * dt), 12, H - 60);
        }
        if (_inside && !_hudInside && _insideAt >= 0 && (now - _insideAt) * 1000 >= _o.SuccessDelayMs) _hudInside = true;
        if (_o.MoveWindowSec > 0 && now - _lastMove > _o.MoveWindowSec)
        {
            _lastMove = now;
            Location = new Point(150 + _rng.Next(0, 120), 120 + _rng.Next(0, 90));
            Write(new { ev = "window-moved", x = Location.X, y = Location.Y });
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        // ground speckle (deterministic) so templates must cope with a textured background
        var rnd = new Random(7);
        using (var b = new SolidBrush(Color.FromArgb(70, 70, 76)))
            for (int i = 0; i < 500; i++) g.FillRectangle(b, rnd.Next(W), rnd.Next(H - 50), 3, 2);
        // door and sign
        using (var door = new SolidBrush(Color.FromArgb(40, 40, 44))) g.FillRectangle(door, _door.X - 14, _door.Y - 20, 28, 40);
        using (var frame = new Pen(Color.FromArgb(150, 150, 160), 2)) g.DrawRectangle(frame, _door.X - 14, _door.Y - 20, 28, 40);
        using (var post = new SolidBrush(Color.FromArgb(120, 100, 70))) { g.FillRectangle(post, _sign.X - 2, _sign.Y - 4, 4, 22); g.FillRectangle(post, _sign.X - 16, _sign.Y - 18, 32, 16); }
        // figure
        if (!_inside)
            using (var fig = new SolidBrush(Color.FromArgb(230, 230, 235))) g.FillEllipse(fig, _pos.X - 9, _pos.Y - 9, 18, 18);
        // prompt (same place and color for the real one and the look-alike)
        using var font = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var yellow = new SolidBrush(Color.FromArgb(200, 210, 70));
        string? prompt = _inside ? null : Dist(_pos, _door) <= _o.Radius ? "[E] Enter" : Dist(_pos, _sign) <= _o.Radius ? "[E] Examine" : null;
        if (prompt != null) g.DrawString(prompt, font, yellow, W / 2f - 36, H - 150);
        if (Now < _flashUntil) g.DrawString(_flash, font, Brushes.Gainsboro, W / 2f - 40, H - 125);
        // bottom bar with the HUD indicator
        using (var bar = new SolidBrush(Color.FromArgb(28, 28, 32))) g.FillRectangle(bar, 0, H - 48, W, 48);
        using (var hud = new SolidBrush(_hudInside ? Color.FromArgb(40, 200, 90) : Color.FromArgb(90, 40, 40))) g.FillRectangle(hud, W - 130, H - 38, 116, 28);
        g.DrawString(_hudInside ? "INSIDE" : "OUTSIDE", font, Brushes.White, W - 112, H - 33);
        g.DrawString($"round {_round}   t {Now - _roundStart:0.0}s", font, Brushes.Gray, 12, H - 33);
    }

    private static float Dist(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private void Write(object rec)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_o.Log)!);
            var line = JsonSerializer.Serialize(rec);
            File.AppendAllText(_o.Log, $"{{\"ts\":\"{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}\",{line[1..]}{Environment.NewLine}");
        }
        catch { }
    }
}
