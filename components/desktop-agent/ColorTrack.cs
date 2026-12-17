using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace DesktopAgent;

// One compact, isolated region of the detector color. No input or fire rights.
internal sealed class ColorTrack(int leadMs)
{
    internal readonly record struct Blob(double X, double Y, int Area);
    internal readonly record struct Estimate(double X, double Y, double FutureX, double FutureY, int Samples,
        int MaxLeadMs = 0, int Width = 1, int Height = 1);
    private readonly (double X, double Y, long At)[] _history = new (double, double, long)[6];
    private int _count;
    private Estimate _latest;
    private int _area;
    private readonly object _gate = new();

    // Compare eight BGRA pixels at a time. Saturation makes the range check
    // inclusive, and a tolerance of 255 on the alpha lane ignores opacity.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int Count(ReadOnlySpan<byte> pixels, int stride, int width, int height,
        (int R, int G, int B) color, int tol, byte[]? mask = null) =>
        Scan(pixels, stride, width, height, color, tol, mask, null, 0, out _);

    // A full point buffer returns the count through the last complete row.
    // Resume that row in mask mode so a dense crop never needs a second scan.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Scan(ReadOnlySpan<byte> pixels, int stride, int width, int height,
        (int R, int G, int B) color, int tol, byte[]? mask, uint[]? points, int start, out int resume)
    {
        resume = height;
        if (tol < 0) return 0;
        int hits = 0;
        var target = Vector256.Create(color.B | color.G << 8 | color.R << 16).AsByte();
        var limit = Vector256.Create(Math.Min(tol, 255) * 0x010101 | unchecked((int)0xff000000)).AsByte();
        for (int y = start; y < height; y++)
        {
            int prior = hits;
            var row = pixels.Slice(y * stride, width * 4);
            int m = (y + 1) * (width + 2) + 1, x = 0;
            if (Avx2.IsSupported)
            {
                for (; x <= width - 8; x += 8)
                {
                    var sample = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(row), (nuint)(x * 4));
                    var diff = Avx2.Or(Avx2.SubtractSaturate(sample, target), Avx2.SubtractSaturate(target, sample));
                    var excess = Avx2.SubtractSaturate(diff, limit).AsInt32();
                    uint bits = Vector256.Equals(excess, Vector256<int>.Zero).ExtractMostSignificantBits();
                    if (bits == 0) continue;
                    if (points != null)
                    {
                        do
                        {
                            if (hits == 4096) { resume = y; return prior; }
                            points[hits++] = (uint)((y << 16) | (x + BitOperations.TrailingZeroCount(bits)));
                            bits &= bits - 1;
                        } while (bits != 0);
                        continue;
                    }
                    hits += BitOperations.PopCount(bits);
                    if (mask == null) continue;
                    while (bits != 0)
                    {
                        mask[m + x + BitOperations.TrailingZeroCount(bits)] = 1;
                        bits &= bits - 1;
                    }
                }
            }
            for (; x < width; x++)
            {
                int p = x * 4;
                if (Math.Abs(row[p] - color.B) > tol || Math.Abs(row[p+1] - color.G) > tol ||
                    Math.Abs(row[p+2] - color.R) > tol) continue;
                if (mask != null) mask[m+x] = 1;
                if (points != null)
                {
                    if (hits == 4096) { resume = y; return prior; }
                    points[hits] = (uint)((y << 16) | x);
                }
                hits++;
            }
        }
        return hits;
    }

    // Use a zero border so four-connected flood fill never wraps around a row.
    // Return the original fraction of ALL matching pixels for calibration and fires.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static double Measure(ReadOnlySpan<byte> pixels, int stride, int width, int height,
        (int R, int G, int B) color, int tol, out Blob? blob, BlobSet? objects = null)
    {
        int pitch = width + 2, size = checked(pitch * (height + 2));
        uint[]? points = null;
        byte[]? mask = null;
        try
        {
            int hits = 0, firstRow = 0;
            if (size >= 512*1024 && width <= 65536 && height <= 65536)
            {
                points = ArrayPool<uint>.Shared.Rent(4096);
                hits = Scan(pixels, stride, width, height, color, tol, null, points, 0, out firstRow);
                if (firstRow == height)
                {
                    blob = Locate(points.AsSpan(0, hits), width, height, objects);
                    return hits / ((double)width * height);
                }
            }
            mask = ArrayPool<byte>.Shared.Rent(size);
            Array.Clear(mask, 0, size);
            for (int i = 0; i < hits; i++)
            {
                uint p = points![i];
                mask[((int)(p >> 16)+1)*pitch + (int)(p & 65535)+1] = 1;
            }
            hits += Scan(pixels, stride, width, height, color, tol, mask, null, firstRow, out _);
            objects?.Clear();
            blob = hits >= 4 ? Largest(mask, size, pitch, hits, objects: objects) : null;
            return hits / ((double)width * height);
        }
        finally
        {
            if (mask != null) ArrayPool<byte>.Shared.Return(mask);
            if (points != null) ArrayPool<uint>.Shared.Return(points);
        }
    }

    // Packed coordinates arrive in arbitrary tile order. Restrict CPU labeling
    // to the bounding box but keep the exact connectivity and ambiguity rules.
    internal static Blob? Locate(ReadOnlySpan<uint> points, int width, int height, BlobSet? objects = null)
    {
        objects?.Clear();
        if (points.Length < 4) return null;
        int left = width, top = height, right = 0, bottom = 0;
        foreach (uint packed in points)
        {
            int x = (int)(packed & 65535), y = (int)(packed >> 16);
            if (x >= width || y >= height) throw new InvalidOperationException("GPU point outside crop");
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        int pitch = right - left + 3;
        long cells = (long)pitch * (bottom - top + 3);
        if (cells >= 512 * 1024 && cells >= points.Length * 2048L && points.Length <= 4096)
            return Sparse(points, objects);
        int size = checked((int)cells);
        var mask = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            Array.Clear(mask, 0, size);
            foreach (uint packed in points)
            {
                int i = ((int)(packed >> 16) - top + 1) * pitch + (int)(packed & 65535) - left + 1;
                if (mask[i] != 0) throw new InvalidOperationException("Duplicate GPU point");
                mask[i] = 1;
            }
            return Largest(mask, size, pitch, points.Length, left, top, objects);
        }
        finally { ArrayPool<byte>.Shared.Return(mask); }
    }

    // Widely separated hits would require clearing and scanning a mostly empty mask.
    // Sort by (y,x), join left/up neighbors, and retain the earliest pixel as root
    // to preserve flood-fill tie order. Packed coordinates and 4096 hits fit int sums.
    internal static Blob? Sparse(ReadOnlySpan<uint> points, BlobSet? objects)
    {
        objects?.Clear();
        if (points.Length > 4096) throw new ArgumentOutOfRangeException(nameof(points));
        var keys = ArrayPool<uint>.Shared.Rent(points.Length);
        var nodes = ArrayPool<(int Parent, int X, int Y, int Area)>.Shared.Rent(points.Length);
        try
        {
            points.CopyTo(keys);
            keys.AsSpan(0, points.Length).Sort();
            int Root(int i)
            {
                while (nodes[i].Parent != i)
                {
                    nodes[i].Parent = nodes[nodes[i].Parent].Parent;
                    i = nodes[i].Parent;
                }
                return i;
            }
            int above = 0;
            for (int i = 0; i < points.Length; i++)
            {
                uint key = keys[i];
                if (i > 0 && keys[i-1] == key) throw new InvalidOperationException("Duplicate GPU point");
                int x = (int)(key & 65535), y = (int)(key >> 16);
                int root = x > 0 && i > 0 && keys[i-1] == key - 1 ? Root(i-1) : i;
                if (y > 0)
                {
                    uint up = key - 65536;
                    while (keys[above] < up) above++;
                    if (keys[above] == up)
                    {
                        int other = Root(above);
                        if (root != i) nodes[Math.Max(root, other)].Parent = Math.Min(root, other);
                        root = Math.Min(root, other);
                    }
                }
                nodes[i] = (root, 0, 0, 0);
            }
            for (int i = 0; i < points.Length; i++)
            {
                ref var node = ref nodes[Root(i)];
                node.X += (int)(keys[i] & 65535);
                node.Y += (int)(keys[i] >> 16);
                node.Area++;
            }
            Blob best = default;
            int second = 0;
            for (int i = 0; i < points.Length; i++)
            {
                var node = nodes[i];
                if (node.Area == 0) continue;
                var b = new Blob((double)node.X / node.Area, (double)node.Y / node.Area, node.Area);
                objects?.Add(b);
                if (node.Area > best.Area) { second = best.Area; best = b; }
                else second = Math.Max(second, node.Area);
            }
            return best.Area >= 4 && second * 2 < best.Area ? best : null;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(keys);
            ArrayPool<(int, int, int, int)>.Shared.Return(nodes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Blob? Largest(byte[] mask, int size, int pitch, int hits, int left = 0, int top = 0, BlobSet? objects = null)
    {
        int[] queue = ArrayPool<int>.Shared.Rent(hits);
        try
        {
            Blob best = default;
            int second = 0, tail = 0;
            for (int start = 0; (start = Array.IndexOf(mask, (byte)1, start, size - start)) >= 0; start++)
            {
                long sx = 0, sy = 0;
                tail = 0;
                Push(start);
                for (int head = 0; head < tail; head++)
                {
                    int i = queue[head];
                    sx += i % pitch - 1;
                    sy += i / pitch - 1;
                    Push(i - 1); Push(i + 1); Push(i - pitch); Push(i + pitch);
                }
                if (tail > best.Area || (objects != null && tail >= 4))
                {
                    var candidate = new Blob((double)(sx + (long)left * tail) / tail,
                        (double)(sy + (long)top * tail) / tail, tail);
                    objects?.Add(candidate);
                    if (tail > best.Area)
                    {
                        second = best.Area;
                        best = candidate;
                        continue;
                    }
                }
                second = Math.Max(second, tail);
            }
            return best.Area >= 4 && second * 2 < best.Area ? best : null;

            void Push(int i)
            {
                if (mask[i] == 0) return;
                mask[i] = 0;
                queue[tail++] = i;
            }
        }
        finally { ArrayPool<int>.Shared.Return(queue); }
    }

    // Fit velocity against actual monotonic sample times, including dropped frames.
    internal Estimate? Update(Blob? blob, long at, int width, int height)
    {
        lock (_gate)
        {
            if (blob is not { } b) { _count = 0; return null; }
            if (_count > 0)
            {
                var prev = _history[_count - 1];
                double dt = Stopwatch.GetElapsedTime(prev.At, at).TotalMilliseconds;
                double dx = b.X - prev.X, dy = b.Y - prev.Y;
                if (dt <= 0 || dt >= 100 || dx*dx + dy*dy > Math.Pow(8 + dt * 4, 2)) _count = 0;
            }
            if (_count == _history.Length)
            {
                --_count;
                Array.Copy(_history, 1, _history, 0, _count);
            }
            _history[_count++] = (b.X, b.Y, at);
            _area = b.Area;
            double t = 0, tt = 0, x = 0, y = 0, tx = 0, ty = 0;
            for (int i = 0; i < _count; ++i)
            {
                var s = _history[i];
                double ms = Stopwatch.GetElapsedTime(at, s.At).TotalMilliseconds;
                t += ms; tt += ms * ms; x += s.X; y += s.Y; tx += ms * s.X; ty += ms * s.Y;
            }
            double den = _count * tt - t * t;
            double scale = _count >= 3 && den > 0 ? leadMs / den : 0;
            return _latest = new Estimate(b.X, b.Y,
                Math.Clamp(b.X + scale * (_count * tx - t * x), 0, width - 1),
                Math.Clamp(b.Y + scale * (_count * ty - t * y), 0, height - 1), _count, leadMs, width, height);
        }
    }

    internal JsonObject? Snapshot(long now)
    {
        lock (_gate)
        {
            if (_count == 0) return null;
            double age = Stopwatch.GetElapsedTime(_history[_count-1].At, now).TotalMilliseconds;
            if (age >= 100) return null;
            return new JsonObject
            {
                ["x"] = Math.Round(_latest.X, 2), ["y"] = Math.Round(_latest.Y, 2),
                ["futureX"] = Math.Round(_latest.FutureX, 2), ["futureY"] = Math.Round(_latest.FutureY, 2),
                ["area"] = _area, ["samples"] = _count, ["leadMs"] = leadMs, ["ageMs"] = Math.Round(age, 2)
            };
        }
    }
}
