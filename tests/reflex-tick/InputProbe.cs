using DesktopAgent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Explicit live test only. No caller-supplied keys, destinations or repeat counts.
internal sealed class InputProbe : Form
{
    private const int Count = 30;
    private const int F24 = 0x87;
    private static readonly int[] UnsafeKeys = [0x10, 0x11, 0x12, 0x5B, 0x5C, 0x1B, F24];
    private readonly string owner = "reflex-input-" + Environment.ProcessId;
    private readonly List<WatchOps.Step> steps = [new("f24", 10, 0)];
    private volatile string? failure;
    private volatile bool armed;
    private int marker, downs, ups, sent;
    private long received;
    private nint hwnd;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    private InputProbe()
    {
        Text = "Agent Hands Kit · F24 test";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(48, 48);
        ClientSize = new Size(320, 72);
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        DoubleBuffered = true;
        Deactivate += (_, _) => { if (armed) failure = "focus lost"; };
        FormClosing += (_, e) => { if (armed) { failure = "closed"; e.Cancel = true; } };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        FrameProbe.Draw(e.Graphics, marker);
        e.Graphics.DrawString("F24 input test   •   Esc to stop", Font, Brushes.White, 10, 32);
    }

    protected override void WndProc(ref Message m)
    {
        if (armed && m.Msg is 0x100 or 0x101 or 0x104 or 0x105)
        {
            if (m.WParam != F24) failure = "other keyboard activity";
            else if (m.Msg == 0x100 && marker == sent && downs == ups && sent == downs + 1)
            {
                Interlocked.Exchange(ref received, Stopwatch.GetTimestamp());
                ++downs;
                marker |= 0x8000;
                Refresh();
            }
            else if (m.Msg == 0x101 && downs == ups + 1) Interlocked.Increment(ref ups);
            else failure = "unexpected key sequence";
        }
        base.WndProc(ref m);
    }

    private JsonNode Agent(string action)
    {
        var request = new JsonObject { ["action"] = action, ["owner"] = owner };
        if (action == "lease-acquire") request["ttl"] = 45;
        if (action == "focus") { request["window"] = hwnd.ToString(); request["strict"] = true; }
        string json = DesktopAgent.Program.SendAsync(request).GetAwaiter().GetResult();
        var reply = JsonNode.Parse(json)!;
        if (reply["ok"]?.GetValue<bool>() != true) throw new Exception(reply["error"]?.ToString() ?? action);
        return reply["data"]!;
    }

    private void CheckLease()
    {
        var lease = Agent("lease-status");
        if (lease["owner"]?.GetValue<string>() != owner || lease["explicit"]?.GetValue<bool>() != true ||
            lease["expiresInSec"]?.GetValue<int>() is not >= 3)
            throw new Exception("lease missing or expiring");
    }

    private string? Guard()
    {
        if (!armed || failure != null) return failure ?? "disarmed";
        foreach (int key in UnsafeKeys)
            if (GetAsyncKeyState(key) < 0) return "modifier, Escape or F24 held";
        return WatchOps.PlanBlocked(owner, hwnd.ToInt64(), null);
    }

    private void Down(string key)
    {
        if (key != "f24" || sent >= Count * 2 || Guard() != null) throw new Exception("input guard");
        Interlocked.Increment(ref sent);
        DesktopOps.KeyDown(key);
    }

    internal static void Run()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var target = new InputProbe();
        _ = target.Handle; // UI thread owns the handle before the worker invokes it.
        var task = Task.Run(() => target.Test());
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        task.GetAwaiter().GetResult();
    }

    private void Test()
    {
        if (Agent("lease-status")["held"]!.GetValue<bool>()) throw new Exception("desktop busy");
        if (Agent("lease-acquire")["acquired"]!.GetValue<bool>() != true) throw new Exception("lease denied");
        bool raised = NativeMethods.timeBeginPeriod(1) == 0;
        try
        {
            var status = Agent("status");
            if (status["locked"]!.GetValue<bool>() || status["stopFilePresent"]!.GetValue<bool>())
                throw new Exception("desktop stopped or locked");
            Point origin = default;
            Invoke((Action)(() =>
            {
                Show();
                hwnd = Handle;
                origin = PointToScreen(Point.Empty);
                Activate();
            }));
            if (NativeMethods.GetForegroundWindow() != hwnd) Agent("focus");
            if (NativeMethods.GetForegroundWindow() != hwnd) throw new Exception("test window not foreground");
            armed = true;
            using var dx = new DxgiCapture();
            using var plans = new PlanScheduler(Down, DesktopOps.KeyUp,
                (_, _, why) => failure = why ?? "superseded");
            foreach (bool gpu in new[] { false, true })
            {
                double[] send = new double[Count], receive = new double[Count], visible = new double[Count];
                for (int i = 0; i < Count; ++i)
                {
                    CheckLease();
                    if (Guard() is string reason) throw new Exception(reason);
                    int id = sent + 1;
                    Invoke((Action)(() => { marker = id; Refresh(); }));
                    long at = Observe(id, gpu ? dx : null, origin);
                    long gen = plans.Start(steps, 0, false, owner, Guard, at);
                    Observe(id | 0x8000, gpu ? dx : null, origin);
                    visible[i] = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
                    if (!SpinWait.SpinUntil(() => Volatile.Read(ref ups) == id || failure != null, 600))
                        throw new Exception("no key release");
                    if (failure != null) throw new Exception(failure);
                    var dispatch = plans.LastWatchDispatch;
                    if (dispatch == null || dispatch.Generation != gen || plans.Held().Length != 0)
                        throw new Exception("incomplete dispatch");
                    send[i] = dispatch.CaptureToSendMs;
                    receive[i] = Stopwatch.GetElapsedTime(at, Interlocked.Read(ref received)).TotalMilliseconds;
                    Thread.Sleep(30);
                }
                Array.Sort(send); Array.Sort(receive); Array.Sort(visible);
                Console.WriteLine($"{(gpu ? "DXGI" : "GDI")} n={Count} send p50/p95/max={send[14]:F3}/{send[28]:F3}/{send[29]:F3}ms over5={Array.FindAll(send, t => t > 5).Length} receive p95={receive[28]:F3}ms visible p95={visible[28]:F3}ms");
            }
            if (sent != 60 || downs != sent || ups != sent || failure != null) throw new Exception("input count mismatch");
        }
        finally
        {
            armed = false;
            if (raised) NativeMethods.timeEndPeriod(1);
            Console.WriteLine($"F24 attempted={sent} received={downs} released={ups}");
            if (Agent("lease-release")["released"]!.GetValue<bool>() != true) throw new Exception("lease release failed");
        }
        Console.WriteLine("INPUT_PROBE_OK");
    }

    private long Observe(int expected, DxgiCapture? dx, Point origin)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1000)
        {
            if (failure != null || NativeMethods.GetForegroundWindow() != hwnd) throw new Exception(failure ?? "focus lost");
            try
            {
                if (dx != null && !dx.Acquire(12)) continue;
                long at = Stopwatch.GetTimestamp();
                using var image = dx == null
                    ? DesktopOps.CaptureBitmap(origin.X, origin.Y, 320, 72)
                    : dx.Copy(origin.X, origin.Y, 320, 72);
                if (dx == null) at = Stopwatch.GetTimestamp();
                if (FrameProbe.Decode(image) == expected) return at;
            }
            finally { dx?.Release(); }
        }
        throw new TimeoutException("marker not observed");
    }
}
