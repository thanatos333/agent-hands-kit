using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DesktopAgent;

// Events are immutable after publication. Readers have independent cursors.
// Only copying references and signalling waiters happen under the producer lock.
internal sealed class ReflexEvents
{
    private const int Capacity = 5000;
    private readonly List<JsonObject> _events = new();
    private long _first;
    internal long Next { get { lock (_events) return _first + _events.Count; } }

    internal long Publish(JsonObject ev)
    {
        lock (_events)
        {
            long seq = _first + _events.Count;
            ev["seq"] = seq;
            ev["t"] = Math.Round(DateTimeOffset.Now.ToUnixTimeMilliseconds() / 1000.0, 3);
            _events.Add(ev);
            if (_events.Count > Capacity) { _events.RemoveRange(0, 1000); _first += 1000; }
            Monitor.PulseAll(_events);
            return seq;
        }
    }

    private static JsonObject[] Filters(JsonObject request)
    {
        if (request["any"] is not JsonArray { Count: >= 1 and <= 16 } cases)
            throw new ArgumentException("expected 1..16 event alternatives");
        var result = new JsonObject[cases.Count];
        for (int i = 0; i < cases.Count; i++)
        {
            if (cases[i] is not JsonObject { Count: 1 } item ||
                item["event"] is not JsonObject filter || !filter.ContainsKey("type"))
                throw new ArgumentException("each event alternative needs an event object with type");
            foreach (var (key, node) in filter)
            {
                bool valid = node is JsonValue value && (key switch
                {
                    "type" or "id" or "det" or "state" or "result" or "origin" or "expect" =>
                        value.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s),
                    "objectId" or "stage" or "gen" or "of" =>
                        value.TryGetValue<long>(out long n) && n >= 0,
                    "complete" or "aligned" or "shadow" or "provisional" => value.TryGetValue<bool>(out _),
                    _ => false
                });
                if (!valid) throw new ArgumentException($"invalid event filter '{key}'");
            }
            result[i] = filter;
        }
        return result;
    }

    private static int Match(JsonObject ev, JsonObject[] filters)
    {
        for (int i = 0; i < filters.Length; i++)
        {
            bool match = true;
            foreach (var (key, value) in filters[i])
            {
                if (JsonNode.DeepEquals(ev[key], value)) continue;
                // Flags are written only when true ("shadow", "provisional", ...): a missing flag is false.
                if (ev[key] == null && value is JsonValue flag && flag.TryGetValue<bool>(out bool b) && !b) continue;
                match = false;
                break;
            }
            if (match) return i;
        }
        return -1;
    }

    internal JsonObject Read(JsonObject request, bool select, Action? check = null)
    {
        var filters = select ? Filters(request) : null;
        int Number(string key, int fallback, int min, int max)
        {
            if (!request.ContainsKey(key)) return fallback;
            if (request[key] is JsonValue v && v.TryGetValue<int>(out int n) && n >= min && n <= max) return n;
            throw new ArgumentException($"{key} must be {min}..{max}");
        }
        int wait = select ? Number("timeoutMs", 5000, 0, 60000) : Number("waitMs", 0, 0, 60000);
        if (select && Number("stableMs", 0, 0, 60000) != 0)
            throw new ArgumentException("stableMs applies to sampled conditions only");
        int limit = select ? 64 : Number("limit", Capacity, 1, Capacity);
        long cursor = select || wait > 0 ? Next : 0;
        if (request.ContainsKey("since") &&
            (request["since"] is not JsonValue since || !since.TryGetValue<long>(out cursor) ||
             (cursor < 0 && (select || request.ContainsKey("limit") || request.ContainsKey("waitMs")))))
            throw new ArgumentException("since must be a nonnegative event cursor");
        long dropped = 0;
        long? cutoff = null;
        long start = Stopwatch.GetTimestamp();
        long Elapsed() => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        while (true)
        {
            check?.Invoke();
            List<JsonObject>? batch = null;
            lock (_events)
            {
                long end = _first + _events.Count;
                // Freeze the backlog at expiry so a stream of unrelated
                // events cannot keep the scan alive indefinitely.
                if (Elapsed() >= wait) cutoff ??= end;
                if (cutoff.HasValue) end = Math.Min(end, cutoff.Value);
                if (cursor > end)
                {
                    if (select || wait > 0) throw new ArgumentException("event cursor ahead of server; read watch-status again");
                    cursor = end;
                }
                if (cursor < _first) { dropped += _first - cursor; cursor = _first; }
                if (cursor < end)
                    batch = _events.GetRange((int)(cursor - _first), (int)Math.Min(end - cursor, limit));
                else if (!cutoff.HasValue)
                {
                    // Check the cursor and enter the wait atomically. Wake
                    // periodically only to recheck STOP and shutdown.
                    Monitor.Wait(_events, (int)Math.Clamp(wait - Elapsed(), 1, 500));
                    continue;
                }
            }
            if (filters == null)
            {
                var events = new JsonArray();
                if (batch != null)
                    foreach (var ev in batch) events.Add(ev.DeepClone());
                var page = new JsonObject { ["events"] = events, ["next"] = cursor + events.Count, ["dropped"] = dropped };
                if (wait > 0 && events.Count == 0) page["timedOut"] = true;
                return page;
            }
            if (batch == null)
                return new JsonObject { ["met"] = false, ["next"] = cursor, ["dropped"] = dropped, ["waitedMs"] = Elapsed() };
            foreach (var ev in batch)
            {
                cursor++;
                int index = Match(ev, filters);
                if (index >= 0)
                    return new JsonObject { ["met"] = true, ["matched"] = index, ["event"] = ev.DeepClone(),
                        ["next"] = cursor, ["dropped"] = dropped, ["waitedMs"] = Elapsed() };
            }
        }
    }
}
