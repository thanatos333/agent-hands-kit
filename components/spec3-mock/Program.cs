using System.Text.Json;

namespace Spec3Mock;

/// <summary>SPEC-3 acceptance fixture. A dedicated window whose only job is
/// to change observable state at recorded times, driven by a command file
/// the driver rewrites (one command per line, consumed in order):
///   win        &lt;delayMs&gt; &lt;token&gt;  show a window titled "Spec3Confirm &lt;token&gt;"
///   uia        &lt;delayMs&gt; &lt;token&gt;  set the main label to "Saved &lt;token&gt;"
///   flicker    &lt;delayMs&gt; &lt;token&gt;  show the confirm window for 30 ms, hide it,
///                                          show it again 250 ms later (stability probes)
///   chain      &lt;firstDelayMs&gt; &lt;gapMs&gt; &lt;count&gt; &lt;prefix&gt;
///                                          show prefix0, then prefix{i+1} gapMs after
///                                          prefix{i} appeared (cascade for sequence totals)
///   reset                              close confirm windows, label back to "Idle"
/// Every applied change is appended to the log as JSON with the wall-clock
/// publish time (unix ms) — the driver measures detection latency from that
/// timestamp, never from when the command was written.</summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MockForm(Options.Parse(args)));
    }
}

internal sealed class Options
{
    public string Cmd = "";
    public string Log = "";
    public static Options Parse(string[] a)
    {
        var o = new Options();
        for (int i = 0; i + 1 < a.Length; i += 2)
        {
            if (a[i] == "--cmd") o.Cmd = a[i + 1];
            if (a[i] == "--log") o.Log = a[i + 1];
        }
        return o;
    }
}

internal sealed class MockForm : Form
{
    private readonly Options _o;
    private readonly Label _label = new() { Text = "Idle", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 14) };
    private readonly List<Form> _confirms = new();
    private int _consumed;
    private readonly object _logLock = new();

    internal MockForm(Options o)
    {
        _o = o;
        Text = "Spec3Mock Main";
        Width = 420; Height = 220;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(80, 80);
        Controls.Add(_label);
        Shown += (_, _) =>
        {
            var t = new Thread(Poll) { IsBackground = true };
            t.Start();
        };
    }

    private void Log(string kind, string token)
    {
        var line = JsonSerializer.Serialize(new { kind, token, publishedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        lock (_logLock) File.AppendAllText(_o.Log, line + "\n");
    }

    private void Poll()
    {
        while (!IsDisposed)
        {
            try
            {
                if (File.Exists(_o.Cmd))
                {
                    var lines = File.ReadAllLines(_o.Cmd);
                    while (_consumed < lines.Length)
                    {
                        var line = lines[_consumed++].Trim();
                        if (line.Length > 0) Dispatch(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    }
                }
            }
            catch (IOException) { /* writer mid-replace */ }
            Thread.Sleep(4);
        }
    }

    private void Dispatch(string[] parts)
    {
        switch (parts[0])
        {
            case "win":
                After(int.Parse(parts[1]), () => ShowConfirm(parts[2], log: true));
                break;
            case "uia":
                After(int.Parse(parts[1]), () => BeginInvoke(() => { _label.Text = "Saved " + parts[2]; Log("uia", parts[2]); }));
                break;
            case "flicker":
                After(int.Parse(parts[1]), () =>
                {
                    var f = ShowConfirm(parts[2], log: true);
                    After(15, () => BeginInvoke(() => { f.Hide(); Log("win-hide", parts[2]); }));
                    After(280, () => BeginInvoke(() => { f.Show(); Log("win", parts[2]); }));
                });
                break;
            case "chain":
                {
                    int first = int.Parse(parts[1]), gap = int.Parse(parts[2]), count = int.Parse(parts[3]);
                    string prefix = parts[4];
                    After(first, () =>
                    {
                        ShowConfirm(prefix + "0", log: true);
                        for (int i = 1; i < count; i++)
                        {
                            int idx = i;
                            After(gap * idx, () => ShowConfirm(prefix + idx, log: true));
                        }
                    });
                    break;
                }
            case "reset":
                BeginInvoke(() =>
                {
                    foreach (var f in _confirms.ToArray()) f.Close();
                    _confirms.Clear();
                    _label.Text = "Idle";
                });
                break;
        }
    }

    private static readonly List<System.Threading.Timer> LiveTimers = new();
    private static void After(int ms, Action act)
    {
        // Keep the timer rooted until it fires: an unreferenced Timer can be
        // collected before its due time (observed: flicker re-show lost).
        System.Threading.Timer? t = null;
        t = new System.Threading.Timer(_ =>
        {
            lock (LiveTimers) LiveTimers.Remove(t!);
            try { act(); } catch { }
            t!.Dispose();
        }, null, ms, Timeout.Infinite);
        lock (LiveTimers) LiveTimers.Add(t);
    }

    private Form ShowConfirm(string token, bool log)
    {
        Form? made = null;
        BeginInvoke(() =>
        {
            var f = new Form
            {
                Text = "Spec3Confirm " + token,
                Width = 300, Height = 140,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(560, 80 + _confirms.Count * 30),
            };
            f.Controls.Add(new Label { Text = "confirm " + token, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
            _confirms.Add(f);
            made = f;
            f.Show();
            if (log) Log("win", token);
        });
        // Callers that need the form (flicker) wait briefly for creation.
        for (int i = 0; i < 200 && made == null; i++) Thread.Sleep(2);
        return made!;
    }
}
