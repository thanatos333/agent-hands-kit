using System.Drawing;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Text.Json.Nodes;

namespace DesktopAgent;

// One immutable, server-named mapping per authenticated local screenshot.
// Dropping our handle never overwrites pixels a slower reader still has mapped.
internal static class SharedFrame
{
    private static readonly Queue<(long Until, MemoryMappedFile File)> Slots = new();
    private static readonly System.Threading.Timer Cleanup = new(_ => Trim(false));

    private static void Trim(bool adding)
    {
        lock (Slots)
        {
            while (Slots.TryPeek(out var item) && (item.Until <= Environment.TickCount64 || adding && Slots.Count >= 4))
                Slots.Dequeue().File.Dispose();
            if (Slots.TryPeek(out var next))
                Cleanup.Change(Math.Max(1L, next.Until - Environment.TickCount64), -1L);
        }
    }

    internal static unsafe JsonObject Capture(int x, int y, int w, int h, long hwnd)
    {
        if (hwnd <= 0 || NativeMethods.GetForegroundWindow().ToInt64() != hwnd ||
            w < 2 || h < 2 || (long)w*h > 1048576)
            throw new AgentError("BAD_ARGUMENT", "sharedFrame requires foreground hwnd and <= 1 Mi pixels");
        var id = Guid.NewGuid();
        int length = 16 + 4*w*h;
        var file = MemoryMappedFile.CreateNew(@"Local\AHK-" + id.ToString("N"), length, MemoryMappedFileAccess.ReadWrite);
        try
        {
            using (var view = file.CreateViewAccessor())
            {
                byte* address = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
                try
                {
                    using (var bmp = new Bitmap(w, h, w*4, PixelFormat.Format32bppRgb, (nint)(address+16)))
                    using (var g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                    if (NativeMethods.GetForegroundWindow().ToInt64() != hwnd)
                        throw new AgentError("WINDOW_MISMATCH", "foreground changed");
                    id.TryWriteBytes(new Span<byte>(address, 16));
                }
                finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
            }
            var answer = new JsonObject { ["sharedFrame"] = id.ToString("N"), ["x"] = x, ["y"] = y,
                ["srcWidth"] = w, ["srcHeight"] = h, ["width"] = w, ["height"] = h };
            lock (Slots)
            {
                Trim(true);
                Slots.Enqueue((Environment.TickCount64 + 1500, file));
                if (Slots.Count == 1) Cleanup.Change(1500, -1);
            }
            return answer;
        }
        catch { file.Dispose(); throw; }
    }
}
