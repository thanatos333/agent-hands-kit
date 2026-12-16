using System.Drawing;

namespace DesktopAgent;

/// <summary>Own each distinct screen rectangle once, only until this tick ends.</summary>
internal sealed class ReflexTick : IDisposable
{
    private readonly Dictionary<Rectangle, Bitmap> _images = new();
    private readonly Func<int, int, int, int, Bitmap> _capture;
    internal ReflexTick(Func<int, int, int, int, Bitmap> capture) => _capture = capture;

    internal Bitmap Get(int[] rect)
    {
        var key = new Rectangle(rect[0], rect[1], rect[2], rect[3]);
        if (!_images.TryGetValue(key, out var image))
        {
            image = _capture(key.X, key.Y, key.Width, key.Height);
            _images.Add(key, image);
        }
        return image;
    }

    public void Dispose()
    {
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear();
    }

    // No busy spin or accumulated catch-up debt. A late tick yields at least 1 ms.
    internal static int Delay(int intervalMs, double elapsedMs, bool periodic) =>
        periodic ? Math.Max(1, (int)Math.Ceiling(intervalMs - elapsedMs)) : intervalMs;
}
