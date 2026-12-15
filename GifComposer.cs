using System.IO;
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

    /// <summary>
    /// The biggest GIF we agree to open: 50 million dots (for example 8192 × 6144).
    /// Even one picture that size needs 200 MB, so anything bigger is refused before we set any memory aside.
    /// </summary>
    public const long MaxDots = 50_000_000;

    /// <param name="maxWidth">Never make pictures wider than this (your screen).</param>
    /// <param name="maxHeight">Never make pictures taller than this.</param>
    /// <param name="memoryBudget">Shrink the pictures until all of them fit in this many bytes.</param>
    /// <param name="cancel">Stops early when nobody needs this GIF any more (for example, you picked another wallpaper).</param>
    public static IEnumerable<GifFrame> Compose(BitmapDecoder decoder, int maxWidth, int maxHeight, long memoryBudget = DefaultMemoryBudget,
        CancellationToken cancel = default)
    {
        var first = decoder.Frames[0];
        int width = ReadInt(decoder.Metadata as BitmapMetadata, "/logscrdesc/Width", 0);
        int height = ReadInt(decoder.Metadata as BitmapMetadata, "/logscrdesc/Height", 0);
        if (width <= 0 || height <= 0) { width = first.PixelWidth; height = first.PixelHeight; }

        // Check the size first, before making any big memory buffers.
        if ((long)width * height > MaxDots)
            throw new InvalidDataException($"This GIF is {width} × {height}, which is too big to play. " +
                                           "Use \"Optimize for my PC\" to turn it into a video first.");

        int stride = width * 4; // 4 bytes for each dot: blue, green, red, see-through
        var canvas = new byte[stride * height];
        byte[]? saved = null;
        WriteableBitmap? fullSize = null; // one full-size working picture, reused for every frame when we shrink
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
            cancel.ThrowIfCancellationRequested();
            // First, clean up after the last piece, the way it asked.
            if (previousDisposal == 2) ClearRect(canvas, width, height, previousRect);            // 2 = wipe it
            else if (previousDisposal == 3 && saved is not null) Buffer.BlockCopy(saved, 0, canvas, 0, canvas.Length); // 3 = put back the old picture

            var metadata = frame.Metadata as BitmapMetadata;
            int left = ReadInt(metadata, "/imgdesc/Left", 0);
            int top = ReadInt(metadata, "/imgdesc/Top", 0);
            int disposal = ReadInt(metadata, "/grctlext/Disposal", 0);
            int delayHundredths = ReadInt(metadata, "/grctlext/Delay", 10);

            if (disposal == 3)
            {
                // Remember the picture so we can put it back later. (One spare buffer, reused, not a new one each time.)
                saved ??= new byte[canvas.Length];
                Buffer.BlockCopy(canvas, 0, saved, 0, canvas.Length);
            }

            // Turn the piece into plain colored dots and paint it on top.
            var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int fw = bgra.PixelWidth, fh = bgra.PixelHeight;
            var pixels = new byte[fw * fh * 4];
            bgra.CopyPixels(pixels, fw * 4, 0);
            DrawOver(canvas, width, height, pixels, fw, fh, left, top);

            BitmapSource image;
            if (scale < 1.0)
            {
                // Copy the dots into the one reused full-size picture, then keep only a small copy of it.
                // (Before, every frame made a brand-new full-size picture first, which used lots of memory for a moment.)
                fullSize ??= new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                fullSize.WritePixels(new Int32Rect(0, 0, width, height), canvas, stride, 0);
                image = new WriteableBitmap(new TransformedBitmap(fullSize, new ScaleTransform(scale, scale)));
            }
            else image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, canvas, stride);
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
        public required CancellationTokenSource Stop; // tells the loader to give up when nobody needs it
        public int Users;
    }

    private static readonly Dictionary<string, Shared> Entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The name a set of GIF pictures is shared under. It includes the file's size and when it was last changed,
    /// so if you edit the GIF, DriftWall makes fresh pictures instead of reusing the old ones.
    /// </summary>
    public static string KeyFor(string path, int width, int height, long memoryBudget)
    {
        var file = new FileInfo(path);
        string version = file.Exists ? $"{file.Length}@{file.LastWriteTimeUtc.Ticks}" : "missing";
        return $"{path}|{version}|{width}x{height}|{memoryBudget}";
    }

    /// <summary>Gets the pictures for this GIF, making them with <paramref name="load"/> only if no one has yet.</summary>
    public static Task<List<GifFrame>> Acquire(string key, Func<CancellationToken, Task<List<GifFrame>>> load)
    {
        if (!Entries.TryGetValue(key, out var shared))
        {
            var stop = new CancellationTokenSource();
            shared = new Shared { Frames = load(stop.Token), Stop = stop };
            Entries[key] = shared;
            var mine = shared;
            // If making them failed (or was stopped), forget it, so the next try starts fresh.
            mine.Frames.ContinueWith(_ => { if (Entries.TryGetValue(key, out var now) && now == mine) Entries.Remove(key); },
                CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.FromCurrentSynchronizationContext());
        }
        shared.Users++;
        return shared.Frames;
    }

    /// <summary>A window is done with this GIF. When no window needs it, its pictures are let go (and loading stops).</summary>
    public static void Release(string key)
    {
        if (Entries.TryGetValue(key, out var shared) && --shared.Users <= 0)
        {
            shared.Stop.Cancel();
            Entries.Remove(key);
        }
    }
}
