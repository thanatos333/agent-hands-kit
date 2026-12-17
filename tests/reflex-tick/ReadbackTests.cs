using DesktopAgent;
using System;
using System.Diagnostics;
using System.Drawing;

internal sealed class ReadbackTests : IReadback
{
    private readonly bool[] ready = new bool[3];
    private readonly bool[] busy = new bool[3];
    private int read = -1;
    private bool fast, defer;
    public void Submit(int index, Rectangle region)
    {
        if (busy[index]) throw new Exception("overwrote busy slot");
        busy[index] = true;
        ready[index] = fast;
    }
    public bool Ready(int index, uint waitMs)
    {
        if (ready[index]) busy[index] = false;
        return ready[index];
    }
    public Bitmap? Read(int index, Rectangle region)
    {
        if (!ready[index]) throw new Exception("read pending slot");
        if (defer) { defer = false; return null; }
        read = index;
        return new Bitmap(region.Width, region.Height);
    }

    internal static void Run()
    {
        var gpu = new ReadbackTests();
        var q = new ReadbackQueue();
        var r = new Rectangle(0,0,4,4);
        static long Ms(int ms) => Stopwatch.Frequency * ms / 1000;
        void Tick(int now, int submit, int expected)
        {
            using var result = q.Pump(gpu, r, Ms(submit), out long at, () => Ms(now));
            if ((expected == 0) != (result == null) || (result != null && at != Ms(expected)))
                throw new Exception($"unexpected readback at {now}");
        }
        Tick(1,1,0);
        Tick(2,2,0);
        Tick(3,3,0);
        Tick(4,4,0);
        if (q.Full != 1) throw new Exception("full queue");
        gpu.ready[1] = gpu.ready[2] = true;
        Tick(5,5,3);
        if (gpu.read != 2 || q.Dropped != 1) throw new Exception("newest wins");
        gpu.ready[0] = true;
        Tick(6,0,0);
        if (q.Dropped != 2) throw new Exception("late older slot");
        r.X++;
        gpu.ready[1] = true;
        Tick(7,7,0);
        q.Invalidate();
        gpu.ready[0] = true;
        Tick(8,8,0);
        gpu.ready[0] = true;
        Tick(24,0,0);
        if (q.Pending || q.Dropped != 5) throw new Exception("invalidated or aged frame");
        Tick(25,25,0);
        Tick(26,26,0);
        Tick(27,27,0);
        gpu.ready[0] = true;
        Tick(28,28,25);
        try { Tick(300,0,0); throw new Exception("missing stall timeout"); }
        catch (TimeoutException) { }
        q.Reset();
        if (q.Pending) throw new Exception("device reset");
        gpu = new ReadbackTests { fast = true, defer = true };
        Tick(301,301,0);
        if (q.Deferred != 1 || !q.Pending) throw new Exception("deferred map");
        Tick(302,0,301);
        Tick(303,303,303);
        // Deterministic load simulation: a transfer takes two frames, with
        // occasional stalls and completions out of order. No live GPU load.
        gpu = new ReadbackTests();
        q.Reset();
        long previous = 0;
        var due = new int[3];
        int count = 0;
        long dropped = q.Dropped, full = q.Full;
        for (int ms = 1; ms < 2050; ms++)
        {
            for (int i = 0; i < 3; i++)
                if (gpu.busy[i] && ms >= due[i]) gpu.ready[i] = true;
            long acquired = ms <= 2000 && ms % 4 == 0 ? Ms(ms) : 0;
            using var image = q.Pump(gpu, r, acquired, out long captured, () => Ms(ms));
            for (int i = 0; i < 3; i++)
                if (gpu.busy[i] && due[i] <= ms)
                    due[i] = ms + (ms % 80 <= 12 ? 29 : 8);
            if (image == null) continue;
            if (captured <= previous || Ms(ms) - captured >= Ms(16))
                throw new Exception("readback timestamp regression or expired image");
            previous = captured;
            count++;
        }
        if (q.Pending || count == 0 || q.Full == full || q.Dropped == dropped ||
            count + q.Dropped - dropped + q.Full - full != 500)
            throw new Exception("readback load accounting");
        Console.WriteLine($"Synthetic transfers=500 delivered={count} dropped={q.Dropped-dropped} full={q.Full-full}");
        Console.WriteLine("READBACK_QUEUE_OK");
    }
}
