using System.Runtime.InteropServices;

namespace DesktopAgent;

/// <summary>SPEC-3 C2: WinEvent adapter for signal waits. A dedicated thread
/// owns the hooks and runs a message loop (WINEVENT_OUTOFCONTEXT delivery
/// needs one). The callback only counts the event and sets a wake handle —
/// it never takes DesktopGate and never evaluates conditions; the waiting
/// thread re-evaluates with ConditionMet after waking. Events are hints:
/// if every notification is lost, the caller's 150 ms periodic re-check
/// still detects the change. Dispose always unhooks (on the hook thread)
/// and joins the pump.</summary>
internal sealed class WinEventSignal : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_OBJECT_CREATE = 0x8000;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0;
    private const uint WM_QUIT = 0x0012;

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public IntPtr Hwnd; public uint Message; public IntPtr WParam; public IntPtr LParam; public uint Time; public int X; public int Y; }

    private readonly ManualResetEventSlim gate = new(false);
    private readonly ManualResetEventSlim ready = new(false);
    private readonly WinEventDelegate callback;
    private readonly Thread pump;
    private IntPtr hookForeground, hookObjects;
    private uint pumpThreadId;
    private int count;
    private bool disposed;

    internal bool Available { get; private set; }
    internal int Count => Volatile.Read(ref count);
    internal WaitHandle WakeHandle => gate.WaitHandle;

    internal WinEventSignal()
    {
        callback = OnEvent;
        pump = new Thread(Pump) { IsBackground = true, Name = "ahk-winevent" };
        pump.Start();
        ready.Wait(2000);
    }

    private void Pump()
    {
        pumpThreadId = GetCurrentThreadId();
        hookForeground = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, callback, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        hookObjects = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, callback, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        Available = hookForeground != IntPtr.Zero || hookObjects != IntPtr.Zero;
        ready.Set();
        while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        if (hookForeground != IntPtr.Zero) UnhookWinEvent(hookForeground);
        if (hookObjects != IntPtr.Zero) UnhookWinEvent(hookObjects);
        hookForeground = hookObjects = IntPtr.Zero;
    }

    private void OnEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        bool relevant = eventType switch
        {
            EVENT_SYSTEM_FOREGROUND => true,
            EVENT_OBJECT_CREATE or EVENT_OBJECT_DESTROY or EVENT_OBJECT_SHOW or EVENT_OBJECT_HIDE or EVENT_OBJECT_NAMECHANGE => idObject == OBJID_WINDOW,
            _ => false,
        };
        if (!relevant) return;
        Interlocked.Increment(ref count);
        try { gate.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Clear the wake handle before sleeping; returns the count so
    /// the caller can attribute the next evaluation to notifications.</summary>
    internal int Consume() { gate.Reset(); return Count; }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (pumpThreadId != 0) PostThreadMessage(pumpThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        pump.Join(2000);
        gate.Dispose();
        ready.Dispose();
    }
}
