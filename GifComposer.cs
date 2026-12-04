using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DriftWall;

internal sealed record GifFrame(BitmapSource Image, TimeSpan Delay);

/// <summary>
/// Builds the full pictures of a GIF.
///
/// Many GIFs save space by only storing the part of the picture that changed.
/// Each piece also says what to do when its turn is over (the GIF "disposal method"):
/// 0 or 1 = leave it, 2 = wipe it ("restore to background"), 3 = put back what was there before ("restore to previous").
/// Windows hands us those pieces as they are, so here we glue them together into whole pictures.
/// </summary>
internal static class GifComposer
{
    /// <summary>The most memory all frames together may use. Bigger GIFs get shrunk to fit.</summary>
    public const long DefaultMemoryBudget = 512L * 1024 * 1024;

    /// <param name="maxWidth">Never make pictures wider than this (your screen).</param>
    /// <param name="maxHeight">Never make pictures taller than this.</param>
    /// <param name="memoryBudget">Shrink the pictures until all of them fit in this many bytes.</param>
    public static IEnumerable<GifFrame> Compose(BitmapDecoder decoder, int maxWidth, int maxHeight, long memoryBudget = DefaultMemoryBudget)
    {
        var first = decoder.Frames[0];
        int width = ReadInt(decoder.Metadata as BitmapMetadata, "/logscrdesc/Width", 0);
        int height = ReadInt(decoder.Metadata as BitmapMetadata, "/logscrdesc/Height", 0);
        if (width <= 0 || height <= 0) { width = first.PixelWidth; height = first.PixelHeight; }

        int stride = width * 4; // 4 bytes for each dot: blue, green, red, see-through
        var canvas = new byte[stride * height];
        byte[]? saved = null;
        int previousDisposal = 0;
        Int32Rect previousRect = Int32Rect.Empty;

        // Not bigger than the screen...
        double scale = Math.Min(1.0, Math.Min((double)Math.Max(1, maxWidth) / width, (double)Math.Max(1, maxHeight) / height));
        // ...and small enough that every frame fits in the memory budget.
        double bytesAtFullSize = (double)stride * height * decoder.Frames.Count;
        if (bytesAtFullSize * scale * scale > memoryBudget)
            scale = Math.Sqrt(memoryBudget / bytesAtFullSize);

        foreach (var frame in decoder.Frames)
        {
            // First, clean up after the last piece, the way it asked.
            if (previousDisposal == 2) ClearRect(canvas, width, height, previousRect);            // 2 = wipe it
            else if (previousDisposal == 3 && saved is not null) Buffer.BlockCopy(saved, 0, canvas, 0, canvas.Length); // 3 = put back the old picture

            var metadata = frame.Metadata as BitmapMetadata;
            int left = ReadInt(metadata, "/imgdesc/Left", 0);
            int top = ReadInt(metadata, "/imgdesc/Top", 0);
            int disposal = ReadInt(metadata, "/grctlext/Disposal", 0);
            int delayHundredths = ReadInt(metadata, "/grctlext/Delay", 10);

            if (disposal == 3) saved = (byte[])canvas.Clone(); // remember the picture so we can put it back later

            // Turn the piece into plain colored dots and paint it on top.
            var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int fw = bgra.PixelWidth, fh = bgra.PixelHeight;
            var pixels = new byte[fw * fh * 4];
            bgra.CopyPixels(pixels, fw * 4, 0);
            DrawOver(canvas, width, height, pixels, fw, fh, left, top);

            BitmapSource image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, canvas, stride);
            if (scale < 1.0)
            {
                // Make a small copy, so the big one can be thrown away.
                image = new WriteableBitmap(new TransformedBitmap(image, new ScaleTransform(scale, scale)));
            }
            image.Freeze(); // frozen pictures can be shared between threads

            // Web browsers show a delay of 0 or 1 as 100 ms. The fastest they go is 20 ms (50 pictures a second).
            int delayMs = delayHundredths <= 1 ? 100 : delayHundredths * 10;
            yield return new GifFrame(image, TimeSpan.FromMilliseconds(Math.Clamp(delayMs, 20, 10_000)));

            previousDisposal = disposal;
            previousRect = new Int32Rect(left, top, fw, fh);
        }
    }

    /// <summary>Paints the piece onto the big picture. See-through dots are skipped.</summary>
    private static void DrawOver(byte[] canvas, int cw, int ch, byte[] src, int sw, int sh, int left, int top)
    {
        for (int y = 0; y < sh; y++)
        {
            int cy = top + y;
            if (cy < 0 || cy >= ch) continue;
            for (int x = 0; x < sw; x++)
            {
                int cx = left + x;
                if (cx < 0 || cx >= cw) continue;
                int s = (y * sw + x) * 4;
                if (src[s + 3] == 0) continue; // in a GIF a dot is either fully see-through or not at all
                int d = (cy * cw + cx) * 4;
                canvas[d] = src[s]; canvas[d + 1] = src[s + 1]; canvas[d + 2] = src[s + 2]; canvas[d + 3] = 255;
            }
        }
    }

    /// <summary>Makes a box on the big picture see-through again.</summary>
    private static void ClearRect(byte[] canvas, int cw, int ch, Int32Rect r)
    {
        int x0 = Math.Max(0, r.X), y0 = Math.Max(0, r.Y);
        int x1 = Math.Min(cw, r.X + r.Width), y1 = Math.Min(ch, r.Y + r.Height);
        for (int y = y0; y < y1; y++)
            Array.Clear(canvas, (y * cw + x0) * 4, Math.Max(0, x1 - x0) * 4);
    }

    private static int ReadInt(BitmapMetadata? metadata, string query, int fallback)
    {
        try
        {
            if (metadata is not null && metadata.ContainsQuery(query) && metadata.GetQuery(query) is { } value)
                return Convert.ToInt32(value);
        }
        catch { }
        return fallback;
    }
}

/// <summary>
/// Lets several wallpaper windows share one set of GIF pictures.
/// With "Every screen", two screens showing the same GIF use the memory once, not twice.
/// When the last window stops using a GIF, its pictures are let go.
/// (Only used from the main thread, so no locks are needed.)
/// </summary>
internal static class GifCache
{
    private sealed class Shared
    {
        public required Task<List<GifFrame>> Frames;
        public int Users;
    }

    private static readonly Dictionary<string, Shared> Entries = new(StringComparer.OrdinalIgnoreCase);

    public static string KeyFor(string path, int width, int height) => $"{path}|{width}x{height}";

    /// <summary>Gets the pictures for this GIF, making them with <paramref name="load"/> only if no one has yet.</summary>
    public static Task<List<GifFrame>> Acquire(string key, Func<Task<List<GifFrame>>> load)
    {
        if (!Entries.TryGetValue(key, out var shared))
        {
            shared = new Shared { Frames = load() };
            Entries[key] = shared;
            var mine = shared;
            // If making them failed, forget it, so the next try starts fresh.
            mine.Frames.ContinueWith(_ => { if (Entries.TryGetValue(key, out var now) && now == mine) Entries.Remove(key); },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.FromCurrentSynchronizationContext());
        }
        shared.Users++;
        return shared.Frames;
    }

    /// <summary>A window is done with this GIF.</summary>
    public static void Release(string key)
    {
        if (Entries.TryGetValue(key, out var shared) && --shared.Users <= 0) Entries.Remove(key);
    }
}
