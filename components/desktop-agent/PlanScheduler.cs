using System.Diagnostics;

namespace DesktopAgent;

/// One interruptible worker for the latest plan and outstanding key releases.
/// All state transitions, including the final gate and key send, share one lock.
internal sealed class PlanScheduler(Action<string> down, Action<string> up,
    Action<long, string, string?> report, Action<int, int>? move = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _held = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private Thread? _worker;
    private bool _closed;
    private long _generation, _start;
    private string _origin = "";
    private Func<string?>? _blocked;
    private Func<string?>? _monitor;
    private const int PollMs = 2;
    private long _checkAt;
    private WatchOps.Step[] _steps = [];
    private int _next;
    private long _captured;
    private int _delayMs;
    internal sealed record Dispatch(long Generation, string Origin, int RequestedDelayMs, double CaptureToSendMs);
    private Dispatch? _last;
    internal const string Superseded = "superseded";
    // One pending relative mouse move (follow correction). Moves never wait for
    // timed key steps, and a newer correction replaces one not yet sent.
    private (int Dx, int Dy, Func<string?> Blocked, Action<string?> Done)? _move;
    internal Dispatch? LastWatchDispatch => Volatile.Read(ref _last);
    private static long Ticks(int ms) => (long)ms * Stopwatch.Frequency / 1000;

    internal long Start(List<WatchOps.Step> steps, int delayMs, bool cancel, string origin, Func<string?> blocked,
        long captured = 0, Func<string?>? monitor = null)
    {
        var ordered = steps.OrderBy(s => s.At).ToArray();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (ordered.Length > 0) EnsureWorker();
            // A monitored plan owns its keys exclusively across replacements.
            Supersede(cancel || monitor != null || _monitor != null);
            if (_failed.Count > 0)
            {
                report(_generation, origin, "previous key release failed");
                Monitor.Pulse(_gate);
                return _generation;
            }
            _origin = origin;
            _blocked = blocked;
            _monitor = ordered.Length > 0 ? monitor : null;
            if (_monitor != null) _checkAt = Stopwatch.GetTimestamp() + Ticks(PollMs);
            _steps = ordered;
            _captured = captured;
            _delayMs = delayMs;
            _start = Stopwatch.GetTimestamp() + Ticks(delayMs);
            Monitor.Pulse(_gate);
            return _generation;
        }
    }

    private void EnsureWorker()
    {
        if (_worker != null) return;
        var worker = new Thread(Run) { IsBackground = true, Name = "plan", Priority = ThreadPriority.AboveNormal };
        worker.Start();
        _worker = worker;
    }

    /// <summary>Queue one relative mouse move, checked against <paramref name="blocked"/> right before it is sent.
    /// <paramref name="done"/> gets null when sent, <see cref="Superseded"/> when a newer move replaced it
    /// unsent, or the blocking reason. Moves are sent in the order they were queued.</summary>
    internal void Move(int dx, int dy, Func<string?> blocked, Action<string?> done)
    {
        if (move == null) throw new InvalidOperationException("this scheduler has no mouse path");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            EnsureWorker();
            _move?.Done(Superseded);
            _move = (dx, dy, blocked, done);
            Monitor.Pulse(_gate);
        }
    }

    internal string[] Held() { lock (_gate) return _held.Keys.ToArray(); }

    internal int ReleaseAll()
    {
        lock (_gate)
        {
            int count = _held.Count;
            _move?.Done(Superseded);
            _move = null;
            Supersede(true);
            Monitor.Pulse(_gate);
            return count - _held.Count;
        }
    }

    private void Supersede(bool release)
    {
        if (_next == 0 && _steps.Length > 0) report(_generation, _origin, null);
        _steps = [];
        _next = 0;
        _blocked = null;
        _monitor = null;
        if (release)
            foreach (var key in _held.Keys.ToArray()) Release(key);
        ++_generation;
    }

    private void Release(string key)
    {
        try { up(key); _held.Remove(key); _failed.Remove(key); }
        catch (Exception e)
        {
            // Retry once, then keep the key visible for explicit release-all.
            _held[key] = _failed.Add(key) ? Stopwatch.GetTimestamp() + Ticks(100) : long.MaxValue;
            Abort("key up: " + e.Message);
        }
    }

    private void Abort(string reason)
    {
        bool release = _monitor != null;
        _monitor = null;
        _steps = [];
        _next = 0;
        _blocked = null;
        report(_generation, _origin, reason);
        if (release)
            foreach (var key in _held.Keys.ToArray())
                if (!_failed.Contains(key)) Release(key);
    }

    private void Run()
    {
        LatencyMode.EnterReflexThread();
        while (true)
        {
            lock (_gate)
            {
                if (_closed) return;
                if (_move is { } pending)
                {
                    _move = null;
                    string? outcome;
                    try
                    {
                        outcome = pending.Blocked();
                        if (outcome == null) move!(pending.Dx, pending.Dy);
                    }
                    catch (Exception e) { outcome = "mouse move: " + e.Message; }
                    pending.Done(outcome);
                    continue;
                }
                long due = _next < _steps.Length ? _start + Ticks(_steps[_next].At) : long.MaxValue;
                string? release = null;
                foreach (var pair in _held)
                    if (pair.Value != long.MaxValue && pair.Value <= due) { due = pair.Value; release = pair.Key; }
                if (due == long.MaxValue)
                {
                    _monitor = null;
                    _blocked = null;
                    Monitor.Wait(_gate);
                    continue;
                }
                if (_monitor != null && _checkAt < due)
                {
                    long remaining = _checkAt - Stopwatch.GetTimestamp();
                    if (remaining > 0)
                    {
                        Monitor.Wait(_gate, (int)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
                        continue;
                    }
                    try
                    {
                        if (_monitor() is string reason) Abort(reason);
                    }
                    catch (Exception e) { Abort("guard: " + e.Message); }
                    _checkAt = Stopwatch.GetTimestamp() + Ticks(PollMs);
                    continue;
                }
                double left = (due - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                if (left >= 2)
                {
                    Monitor.Wait(_gate, (int)left - 1);
                    continue;
                }
                if (left <= 0)
                {
                    if (release != null) { Release(release); continue; }
                    var step = _steps[_next];
                    try
                    {
                        if (_blocked!() is string reason) { Abort(reason); continue; }
                        down(step.Key);
                        _held[step.Key] = _start + Ticks(step.At + step.Ms);
                        if (_next == 0 && _captured != 0)
                            Volatile.Write(ref _last, new Dispatch(_generation, _origin, _delayMs + step.At,
                                Stopwatch.GetElapsedTime(_captured).TotalMilliseconds));
                        if (++_next == _steps.Length) _blocked = null;
                    }
                    catch (Exception e) { Abort("key down: " + e.Message); }
                    continue;
                }
            }
            // Recheck the queue and cancellation between short spins.
            Thread.SpinWait(64);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            ReleaseAll();
        }
        _worker?.Join();
    }
}
