using DesktopAgent;
using System;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;

// Reflex scheduling (gate 5) is opt-in. By default nothing changes: no MMCSS, no power-throttling
// request, threads stay AboveNormal. AHK_REFLEX_MMCSS=1 joins MMCSS (and enables the GC low-latency
// arm in the watcher); AHK_REFLEX_THROTTLE=0 opts the process out of power throttling.
internal static class LatencyModeTests
{
    [DllImport("kernel32.dll")] private static extern int GetThreadPriority(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();

    internal static void Run()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
        }
        string? mmcssBefore = Environment.GetEnvironmentVariable("AHK_REFLEX_MMCSS");
        string? throttleBefore = Environment.GetEnvironmentVariable("AHK_REFLEX_THROTTLE");

        Check(Marshal.SizeOf<LatencyMode.PowerThrottling>() == 12, "PROCESS_POWER_THROTTLING_STATE size");
        var request = LatencyMode.Unthrottled();
        Check(request.Version == 1 && request.ControlMask == 0x5 && request.StateMask == 0, "unthrottled request");

        // Default: both switches off.
        Environment.SetEnvironmentVariable("AHK_REFLEX_MMCSS", null);
        Environment.SetEnvironmentVariable("AHK_REFLEX_THROTTLE", null);
        Check(!LatencyMode.MmcssEnabled && !LatencyMode.ThrottleOptOut, "off by default");
        Check(!LatencyMode.DisableThrottling(), "default leaves power throttling to the OS");
        Environment.SetEnvironmentVariable("AHK_REFLEX_MMCSS", "0");
        Environment.SetEnvironmentVariable("AHK_REFLEX_THROTTLE", "1");
        Check(!LatencyMode.MmcssEnabled && !LatencyMode.ThrottleOptOut, "explicit off values stay off");

        // Opt-in.
        Environment.SetEnvironmentVariable("AHK_REFLEX_THROTTLE", "0");
        Check(LatencyMode.ThrottleOptOut && LatencyMode.DisableThrottling(), "opt-in opts out of power throttling");

        int Priority(string? mmcss)
        {
            int result = 0;
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Environment.SetEnvironmentVariable("AHK_REFLEX_MMCSS", mmcss);
                    nint handle = LatencyMode.EnterReflexThread();
                    result = GetThreadPriority(GetCurrentThread());
                    Check((handle != 0) == (mmcss == "1"), mmcss == "1" ? "opt-in joins MMCSS" : "default skips MMCSS");
                    LatencyMode.LeaveReflexThread(handle);
                }
                catch (Exception e) { failure = e; }
            });
            thread.Start();
            thread.Join();
            if (failure != null) throw failure;
            return result;
        }
        int plain = Priority(null), boosted = Priority("1");
        Check(plain == 1, $"default thread stays AboveNormal (got {plain})");
        Check(boosted > plain, $"MMCSS raises the thread above AboveNormal (got {boosted})");

        var before = GCSettings.LatencyMode;
        LatencyMode.Arm(true);
        LatencyMode.Arm(true);
        Check(GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency, "low latency while armed");
        LatencyMode.Arm(false);
        Check(GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency, "still armed by the second loop");
        LatencyMode.Arm(false);
        Check(GCSettings.LatencyMode == before, "restored when the last loop stops");

        Environment.SetEnvironmentVariable("AHK_REFLEX_MMCSS", mmcssBefore);
        Environment.SetEnvironmentVariable("AHK_REFLEX_THROTTLE", throttleBefore);
        Console.WriteLine($"LATENCY_MODE_OK default=off priority default={plain} mmcss={boosted}");
    }
}
