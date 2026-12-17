using System.Drawing;

namespace DesktopAgent;

/// <summary>Own each distinct screen rectangle once, only until this tick ends.</summary>
internal sealed class ReflexTick : IDisposable
{
    private readonly Dictionary<Rectangle, (Bitmap Image, long Captured)> _images = new();
    private readonly Func<int, int, int, int, Bitmap> _capture;
    internal ReflexTick(Func<int, int, int, int, Bitmap> capture) => _capture = capture;

    internal Bitmap Get(int[] rect) => Get(rect, out _);
    internal bool Contains(int[] rect) => _images.ContainsKey(new Rectangle(rect[0], rect[1], rect[2], rect[3]));

    internal Bitmap Get(int[] rect, out long captured)
    {
        var key = new Rectangle(rect[0], rect[1], rect[2], rect[3]);
        if (!_images.TryGetValue(key, out var entry))
        {
            var image = _capture(key.X, key.Y, key.Width, key.Height);
            entry = (image, System.Diagnostics.Stopwatch.GetTimestamp());
            _images.Add(key, entry);
        }
        captured = entry.Captured;
        return entry.Image;
    }

    public void Dispose()
    {
        foreach (var entry in _images.Values) entry.Image.Dispose();
        _images.Clear();
    }

    // No busy spin or accumulated catch-up debt. A late tick yields at least 1 ms.
    internal static int Delay(int intervalMs, double elapsedMs, bool periodic) =>
        periodic ? Math.Max(1, (int)Math.Ceiling(intervalMs - elapsedMs)) : intervalMs;
}
