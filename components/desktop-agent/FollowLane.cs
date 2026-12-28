using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DesktopAgent;

// One latest-value mailbox per opted-in follow. The capture thread never waits
// on a decision. A lost target invalidates queued moves immediately, even if a
// new observation replaces the loss before the decision worker wakes up.
internal sealed class FollowLane(WatchOps.Watch watch, int decisionMs, int inputMs, int ageMs)
{
    private readonly object _gate = new();
    private bool _running, _pending, _reset;
    private long _version, _lastDecision, _lastInput, _drops, _decisions, _throttled, _late;
    private (ColorTrack.Blob? Blob, long At, int Width, int Height) _latest;
    internal long Dxgi, Fallback, Sent;
    private readonly long[] _latency = new long[102];

    internal void Offer(ColorTrack.Blob? blob, long captured, int width, int height)
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _version);
            if (blob == null) _reset = true;
            if (_pending) Interlocked.Increment(ref _drops);
            _latest = (blob, captured, width, height);
            _pending = true;
            if (_running) return;
            _running = true;
            ThreadPool.QueueUserWorkItem(_ => Drain());
        }
    }

    private void Drain()
    {
        try
        {
            while (watch.LiveBlock() == null)
            {
                (ColorTrack.Blob? Blob, long At, int Width, int Height) sample;
                long version;
                bool reset;
                lock (_gate)
                {
                    if (!_pending) { _running = false; return; }
                    int wait = decisionMs - (int)Math.Min(decisionMs, Stopwatch.GetElapsedTime(_lastDecision).TotalMilliseconds);
                    if (!_reset && wait > 0) { Monitor.Wait(_gate, wait); continue; }
                    sample = _latest;
                    reset = _reset;
                    _pending = _reset = false;
                    version = _version;
                }
                _lastDecision = Stopwatch.GetTimestamp();
                if (reset && sample.Blob != null) watch.Decide(null, 0, 0, 0, version);
                if (sample.Blob != null && Expired(sample.At))
                {
                    Interlocked.Increment(ref _late);
                    watch.Decide(null, 0, 0, 0, version);
                    continue;
                }
                watch.Decide(sample.Blob, sample.At, sample.Width, sample.Height, version);
                Interlocked.Increment(ref _decisions);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _version);
            watch.Removed = true;
            Server.Log("follow-lane", ex.GetType().Name, false);
        }
        lock (_gate) _running = false;
    }

    private bool Expired(long at) => at <= 0 || at > Stopwatch.GetTimestamp() ||
        Stopwatch.GetElapsedTime(at).TotalMilliseconds >= ageMs;

    // Called under the existing plan scheduler lock, after its input gates.
    internal string? Check(long version, long captured)
    {
        if (version != Interlocked.Read(ref _version)) return PlanScheduler.Superseded;
        if (Expired(captured)) { Interlocked.Increment(ref _late); return "FRAME_EXPIRED"; }
        if (Stopwatch.GetElapsedTime(_lastInput).TotalMilliseconds < inputMs)
        {
            Interlocked.Increment(ref _throttled);
            return "INPUT_RATE";
        }
        _lastInput = Stopwatch.GetTimestamp();
        return null;
    }

    internal void Record(long at)
    {
        int slot = (int)Math.Clamp(Math.Ceiling(Stopwatch.GetElapsedTime(at).TotalMilliseconds), 0, 101);
        Interlocked.Increment(ref _latency[slot]);
        Interlocked.Increment(ref Sent);
    }

    internal JsonObject Stats()
    {
        long sent = Interlocked.Read(ref Sent), total = 0;
        int p95 = 0;
        for (; p95 < 101; p95++)
        {
            total += Interlocked.Read(ref _latency[p95]);
            if (total * 100 >= sent * 95) break;
        }
        return new JsonObject {
            ["decisionMs"] = decisionMs, ["inputMs"] = inputMs, ["maxAgeMs"] = ageMs,
            ["decisions"] = Interlocked.Read(ref _decisions), ["replaced"] = Interlocked.Read(ref _drops),
            ["late"] = Interlocked.Read(ref _late), ["rateLimited"] = Interlocked.Read(ref _throttled),
            ["dxgi"] = Interlocked.Read(ref Dxgi), ["gdiFallback"] = Interlocked.Read(ref Fallback),
            ["sent"] = sent, ["frameToMoveP95ms"] = sent == 0 ? null : p95
        };
    }
}
