using System.Diagnostics;
using System.Text.Json.Nodes;
using Blob = DesktopAgent.ColorTrack.Blob;

namespace DesktopAgent;

// Keep only the largest components, with stable scan-order ties.
internal sealed class BlobSet
{
    private readonly Blob[] _items = new Blob[8];
    internal int Count { get; private set; }
    internal bool Truncated { get; private set; }
    internal Blob this[int i] => _items[i];
    internal void Clear() { Count = 0; Truncated = false; }
    internal bool SameAs(BlobSet other) =>
        Truncated == other.Truncated && _items.AsSpan(0, Count).SequenceEqual(other._items.AsSpan(0, other.Count));
    internal void CopyTo(BlobSet other)
    {
        Array.Copy(_items, other._items, Count);
        other.Count = Count;
        other.Truncated = Truncated;
    }
    internal void Add(Blob b)
    {
        if (b.Area < 4) return;
        if (Count == _items.Length) Truncated = true;
        int i = Count;
        while (i > 0 && _items[i-1].Area < b.Area)
        {
            if (i < _items.Length) _items[i] = _items[i-1];
            --i;
        }
        if (i == _items.Length) return;
        _items[i] = b;
        Count = Math.Min(Count + 1, _items.Length);
    }
}

// Shadow-only association. A missed object retains its ID for up to 100 ms,
// but absent objects never appear in the current visible list.
internal sealed class MultiTrack(int limit, int leadMs)
{
    private sealed class Item(int id, int lead)
    {
        internal readonly int Id = id;
        internal readonly ColorTrack Track = new(lead);
        internal long At;
        internal Blob Last;
        internal long PreviousAt;
        internal Blob Previous;
        internal ColorTrack.Estimate? Estimate;
        internal double Vx, Vy;
        internal bool Visible;
    }

    private readonly List<Item> _items = new(8);
    private int _nextId;
    private long _lastTime;
    private bool _complete;
    internal Action<int, bool>? VisibilityChanged;

    private void Visible(Item item, bool visible)
    {
        if (item.Visible == visible) return;
        item.Visible = visible;
        VisibilityChanged?.Invoke(item.Id, visible);
    }

    internal void Reset()
    {
        lock (_items)
        {
            foreach (var item in _items) Visible(item, false);
            _items.Clear();
            _complete = false;
        }
    }

    internal void Update(BlobSet? observations, long now, int width, int height)
    {
        lock (_items)
        {
            if (now <= _lastTime) { Reset(); return; }
            _lastTime = now;
            for (int i = _items.Count - 1; i >= 0; --i)
                if (Stopwatch.GetElapsedTime(_items[i].At, now).TotalMilliseconds >= 100)
                {
                    Visible(_items[i], false);
                    _items.RemoveAt(i);
                }

            int n = Math.Min(limit, observations?.Count ?? 0);
            // A perfect overlap can look exactly like one normal-sized component.
            // Reserve both IDs without feeding a shared observation into either history.
            int contested = 0, claimed = 0;
            if (n > 0 && n < _items.Count)
            {
                foreach (var item in _items)
                {
                    double dt = Stopwatch.GetElapsedTime(item.At, now).TotalMilliseconds;
                    double best = item.Last.Area;
                    int nearest = 0;
                    for (int j = 0; j < n; ++j)
                    {
                        var b = observations![j];
                        if ((double)b.Area / item.Last.Area is < 0.6 or > 1.65) continue;
                        double dx = b.X - item.Last.X - dt * item.Vx;
                        double dy = b.Y - item.Last.Y - dt * item.Vy;
                        double d = dx * dx + dy * dy;
                        if (d <= best) { best = d; nearest = 1 << j; }
                    }
                    contested |= claimed & nearest;
                    claimed |= nearest;
                }
            }
            int states = 1 << n;
            Span<double> distance = stackalloc double[64];
            Span<int> match = stackalloc int[8];
            for (int i = _items.Count - 1; i >= 0; --i)
            {
                var item = _items[i];
                double dt = Stopwatch.GetElapsedTime(item.At, now).TotalMilliseconds;
                double range = Math.Min(120, 8 + 4 * dt);
                for (int j = 0; j < n; ++j)
                {
                    var b = observations![j];
                    double dx = b.X - item.Last.X - dt * item.Vx;
                    double dy = b.Y - item.Last.Y - dt * item.Vy;
                    double ratio = (double)b.Area / item.Last.Area;
                    double d = (dx * dx + dy * dy) / (range * range);
                    distance[i*n+j] = ratio is < 0.6 or > 1.65 || d > 1 ? double.PositiveInfinity :
                        d + Math.Abs(1 - ratio);
                }
            }
            Assign(distance, n, contested, match[.._items.Count]);
            int used = contested;
            for (int i = 0; i < _items.Count; ++i)
            {
                int j = match[i];
                if (j < 0) { Visible(_items[i], false); continue; }
                used |= 1 << j;
                Observe(_items[i], observations![j]);
            }
            for (int j = 0; j < n && _items.Count < limit; ++j)
            {
                if ((used & (1 << j)) != 0) continue;
                var item = new Item(++_nextId, leadMs);
                Observe(item, observations![j]);
                used |= 1 << j;
                _items.Add(item);
            }
            _complete = observations is { Truncated: false } && observations.Count == n &&
                contested == 0 && used == states - 1;

            void Observe(Item item, Blob b)
            {
                if (item.At > 0)
                {
                    // A late frame followed by an early one exaggerates velocity.
                    // Average over two intervals unless motion reversed or paused.
                    double dx = b.X - item.Last.X, dy = b.Y - item.Last.Y;
                    bool smooth = item.PreviousAt > 0 &&
                        dx * (item.Last.X - item.Previous.X) + dy * (item.Last.Y - item.Previous.Y) > 0;
                    var from = smooth ? item.Previous : item.Last;
                    double dt = Stopwatch.GetElapsedTime(smooth ? item.PreviousAt : item.At, now).TotalMilliseconds;
                    item.Vx = Math.Clamp((b.X - from.X) / dt, -4, 4);
                    item.Vy = Math.Clamp((b.Y - from.Y) / dt, -4, 4);
                }
                item.PreviousAt = item.At;
                item.Previous = item.Last;
                item.At = now;
                item.Last = b;
                Visible(item, true);
                item.Estimate = item.Track.Update(b, now, width, height);
            }
        }
    }

    // Distinct row minima attain the global lower bound. Never resolve a
    // collision greedily: the second-best choice may strand another ID.
    internal static void Assign(ReadOnlySpan<double> distance, int n, int contested, Span<int> match)
    {
        int used = contested;
        for (int i = 0; i < match.Length; i++)
        {
            double best = 16;
            int pick = -1;
            for (int j = 0; j < n; j++)
            {
                double cost = distance[i*n+j];
                if ((contested & (1 << j)) == 0 && cost < best) { best = cost; pick = j; }
            }
            match[i] = pick;
            if (pick < 0) continue;
            if ((used & (1 << pick)) != 0)
            {
                ResolveConflict(distance, n, contested, match);
                return;
            }
            used |= 1 << pick;
        }
    }

    private static void ResolveConflict(ReadOnlySpan<double> distance, int n, int used, Span<int> match)
    {
        int states = 1 << n;
        Span<sbyte> choices = stackalloc sbyte[match.Length * states];
        Span<double> costs = stackalloc double[states];
        costs.Clear();
        for (int i = match.Length - 1; i >= 0; --i)
        {
            // Ascending masks leave every strict superset on the previous row.
            for (int mask = 0; mask < states; ++mask)
            {
                double best = 16 + costs[mask];
                int pick = -1;
                for (int j = 0; j < n; ++j)
                {
                    int bit = 1 << j;
                    if ((mask & bit) != 0) continue;
                    double cost = distance[i*n+j] + costs[mask | bit];
                    if (cost < best) { best = cost; pick = j; }
                }
                costs[mask] = best;
                choices[i*states+mask] = (sbyte)pick;
            }
        }
        for (int i = 0; i < match.Length; i++)
        {
            int pick = match[i] = choices[i*states+used];
            if (pick >= 0) used |= 1 << pick;
        }
    }

    // Selection is local to this registration. Never replace a previously selected ID.
    internal ColorTrack.Estimate? Select(long at, int x, int y, int radius, ref int id)
    {
        lock (_items)
        {
            if (id == 0 && !_complete) return null;
            Item? candidate = null;
            foreach (var item in _items)
            {
                if (!item.Visible || item.At != at) continue;
                if (id != 0)
                {
                    if (item.Id == id) return item.Estimate;
                    continue;
                }
                double dx = item.Last.X - x, dy = item.Last.Y - y;
                if (dx * dx + dy * dy > (double)radius * radius) continue;
                if (candidate != null) return null;
                candidate = item;
            }
            if (candidate == null) return null;
            id = candidate.Id;
            return candidate.Estimate;
        }
    }

    internal JsonArray Snapshot(long now)
    {
        lock (_items)
        {
            var result = new JsonArray();
            foreach (var item in _items)
            {
                if (!item.Visible || item.Track.Snapshot(now) is not { } data) continue;
                data["id"] = item.Id;
                result.Add(data);
            }
            return result;
        }
    }
}
