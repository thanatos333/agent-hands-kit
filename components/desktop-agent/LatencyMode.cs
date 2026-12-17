using System.Runtime;
using System.Runtime.InteropServices;

namespace DesktopAgent;

// Optional scheduling for the reflex path (watcher and plan threads). OFF by default.
// 1. The resident server runs hidden, so Windows 11 may treat it as a background
//    process: EcoQoS lowers its clock and its timeBeginPeriod(1) can be ignored.
//    AHK_REFLEX_THROTTLE=0 opts the process out of both throttles.
// 2. AHK_REFLEX_MMCSS=1: reflex threads join the MMCSS "Games" task, so a busy desktop at normal
//    priority does not preempt a frame in the middle of its work. MMCSS keeps a
//    share of CPU for everything else (SystemResponsiveness), unlike raw realtime.
// 3. With AHK_REFLEX_MMCSS=1 the GC also avoids blocking gen2 collections while watches are armed.
// Measured (tests/reflex-tick/RESULTS.md, "Reflex thread scheduling"): frames over 5 ms are
// preemption inside the DXGI copy, seen only under all-core CPU load. An interleaved A/B did
// not show these settings reducing them reproducibly, so they stay opt-in.
internal static class LatencyMode
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct PowerThrottling { public uint Version, ControlMask, StateMask; }
    internal const int ProcessPowerThrottling = 4;
    internal const uint ExecutionSpeed = 0x1, IgnoreTimerResolution = 0x4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(nint process, int infoClass, ref PowerThrottling info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(nint process, int infoClass, ref PowerThrottling info, int size);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);
    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvSetMmThreadPriority(nint handle, int priority);

    internal static bool MmcssEnabled => Environment.GetEnvironmentVariable("AHK_REFLEX_MMCSS") == "1";
    internal static bool ThrottleOptOut => Environment.GetEnvironmentVariable("AHK_REFLEX_THROTTLE") == "0";

    /// <summary>The power-throttling request: control both bits, leave both off.</summary>
    internal static PowerThrottling Unthrottled() => new()
    {
        Version = 1, ControlMask = ExecutionSpeed | IgnoreTimerResolution, StateMask = 0
    };

    /// <summary>With AHK_REFLEX_THROTTLE=0, opt the process out of EcoQoS and timer-resolution throttling. False when off or refused.</summary>
    internal static bool DisableThrottling()
    {
        if (!ThrottleOptOut) return false;
        var state = Unthrottled();
        return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottling>());
    }

    internal static PowerThrottling? QueryThrottling()
    {
        var state = new PowerThrottling { Version = 1 };
        return GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottling>())
            ? state : null;
    }

    /// <summary>Called first on a reflex thread (already AboveNormal). Returns the MMCSS handle (0 when not joined).</summary>
    internal static nint EnterReflexThread()
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        if (!MmcssEnabled) return 0;
        try
        {
            uint index = 0;
            nint handle = AvSetMmThreadCharacteristicsW("Games", ref index);
            if (handle != 0) AvSetMmThreadPriority(handle, 1); // AVRT_PRIORITY_HIGH
            return handle;
        }
        catch (DllNotFoundException) { return 0; }
        catch (EntryPointNotFoundException) { return 0; }
    }

    internal static void LeaveReflexThread(nint handle)
    {
        if (handle != 0) AvRevertMmThreadCharacteristics(handle);
    }

    private static int _armed;
    private static GCLatencyMode _previous;
    /// <summary>Reference-counted: SustainedLowLatency while at least one reflex loop runs.</summary>
    internal static void Arm(bool on)
    {
        if (on)
        {
            if (Interlocked.Increment(ref _armed) == 1) { _previous = GCSettings.LatencyMode; GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; }
        }
        else if (Interlocked.Decrement(ref _armed) == 0) GCSettings.LatencyMode = _previous;
    }
}
