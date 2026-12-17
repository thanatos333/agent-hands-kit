using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using DesktopAgent;

// Exercise the production worker and runtime gates. The only destination is
// our own UI thread. Never inject keyboard or mouse events into the desktop.
internal sealed class DispatchProbe : IDisposable
{
    private readonly PlanScheduler _plans;
    private readonly List<double> _posted = new();
    private readonly List<double> _received = new();
    private readonly List<WatchOps.Step> _steps = [new("probe", 10, 0)];
    private long _acquired;
    private int _scheduled, _superseded;
    private string? _blocked;

    internal DispatchProbe(Control target)
    {
        _plans = new PlanScheduler(_ =>
        {
            // Scheduler.Start and this callback serialize via its monitor.
            long start = _acquired;
            target.BeginInvoke((Action)(() =>
            {
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                lock (_received) _received.Add(ms);
            }));
            _posted.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }, _ => { }, (_, _, reason) =>
        {
            if (reason == null) _superseded++;
            else _blocked = reason;
        });
    }

    internal void Schedule(long acquired)
    {
        ++_scheduled;
        _plans.Start(_steps, 0, false, "probe", () =>
        {
            _acquired = acquired;
            return WatchOps.PlanBlocked("frame-probe", 0, null);
        });
    }

    internal void Summarize()
    {
        // Snapshot after draining pending downs. The producer keeps pumping the UI.
        if (!SpinWait.SpinUntil(() =>
        {
            lock (_received) return _received.Count + Volatile.Read(ref _superseded) == _scheduled
                || Volatile.Read(ref _blocked) != null;
        }, 1500)) throw new TimeoutException("probe callback not delivered");
        _plans.ReleaseAll();
        if (_blocked != null) throw new InvalidOperationException(_blocked);
        int n = _posted.Count;
        if (n == 0 || n != _received.Count || n + _superseded != _scheduled)
            throw new InvalidOperationException("incomplete dispatch sample");
        _posted.Sort();
        _received.Sort();
        Console.WriteLine($"Dispatch queued={n} superseded={_superseded} acquire-to-queue p50/p95/p99={_posted[n/2]:F3}/{_posted[n*95/100]:F3}/{_posted[n*99/100]:F3}ms over5ms={_posted.FindAll(ms => ms > 5).Count} acquire-to-UI p95={_received[n*95/100]:F3}ms");
    }

    public void Dispose() => _plans.Dispose();
}
