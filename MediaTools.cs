using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DriftWall;

/// <summary>Which kinds of files DriftWall can use.</summary>
public static class MediaFiles
{
    public static readonly string[] Extensions = [".gif", ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".wmv", ".avi"];

    public static bool IsMedia(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public const string DialogFilter =
        "Moving wallpapers|*.gif;*.mp4;*.m4v;*.mov;*.webm;*.mkv;*.wmv;*.avi|GIF files|*.gif|Video files|*.mp4;*.m4v;*.mov;*.webm;*.mkv;*.wmv;*.avi";
}

public enum LoopStyle
{
    Crossfade, // the end slowly fades into the start
    PingPong,  // play forward, then backward
}

/// <summary>
/// Tools that change video files, using the free program FFmpeg (https://ffmpeg.org).
/// DriftWall does not ship FFmpeg. If it is installed (for example with "winget install Gyan.FFmpeg"),
/// or if ffmpeg.exe is next to DriftWall.exe, these tools light up.
/// We never change your original file. We always make a new one.
/// </summary>
public static class MediaTools
{
    public static string OutputFolder => Path.Combine(SettingsStore.DataFolder, "made");

    /// <summary>Where ffmpeg.exe is, or null if we can't find it.</summary>
    public static string? FfmpegPath
    {
        get
        {
            var places = new List<string> { AppContext.BaseDirectory, Path.Combine(SettingsStore.DataFolder, "tools") };
            places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"));
            foreach (var place in places)
            {
                try
                {
                    var candidate = Path.Combine(place.Trim().Trim('"'), "ffmpeg.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { /* a strange folder name in PATH; skip it */ }
            }
            return null;
        }
    }

    /// <summary>
    /// "Optimize for my PC": makes a copy that is just big enough for your screen, 30 pictures a second,
    /// with no sound, in the format Windows plays most easily. Also makes a tiny "lite" copy for battery time.
    /// GIFs become MP4s, which use far less memory.
    /// </summary>
    public static async Task<(string Full, string Lite)> OptimizeAsync(string input, int screenWidth, int screenHeight,
        IProgress<double>? progress, CancellationToken cancel)
    {
        var info = await ProbeAsync(input, cancel);
        var (width, height) = CoverSize(info.Width, info.Height, screenWidth, screenHeight);
        var (liteWidth, liteHeight) = CoverSize(info.Width, info.Height, Even(screenWidth * 720.0 / Math.Max(1, screenHeight)), 720);

        Directory.CreateDirectory(OutputFolder);
        string name = UniqueName(input);
        string full = Path.Combine(OutputFolder, $"{name}-optimized.mp4");
        string lite = Path.Combine(OutputFolder, $"{name}-lite.mp4");

        // Never add pictures that aren't there: a 24 fps clip stays 24 fps (30 is the most we keep).
        string fps = FpsText(Math.Min(30, info.Fps ?? 30));
        string liteFps = FpsText(Math.Min(15, info.Fps ?? 15));

        // Both copies are first made as temporary files. Only when BOTH worked and look right do they
        // take their real names. If anything fails or you press Cancel, the temporary files are thrown away
        // and the copies you already had stay exactly as they were.
        string fullTemp = TempNameFor(full), liteTemp = TempNameFor(lite);
        try
        {
            await RunAsync($"-y -i \"{input}\" -an -vf \"scale={width}:{height}:flags=lanczos,fps={fps}\" " +
                           "-c:v libx264 -preset slow -crf 22 -pix_fmt yuv420p -movflags +faststart " + $"\"{fullTemp}\"",
                info.Duration, Part(progress, 0, 0.75), cancel);
            await RunAsync($"-y -i \"{input}\" -an -vf \"scale={liteWidth}:{liteHeight}:flags=bicubic,fps={liteFps}\" " +
                           "-c:v libx264 -preset medium -crf 27 -pix_fmt yuv420p -movflags +faststart " + $"\"{liteTemp}\"",
                info.Duration, Part(progress, 0.75, 1), cancel);
            await CheckOutputAsync(fullTemp, cancel);
            await CheckOutputAsync(liteTemp, cancel);
            return (MoveIntoPlace(fullTemp, full), MoveIntoPlace(liteTemp, lite));
        }
        finally
        {
            DeleteQuietly(fullTemp);
            DeleteQuietly(liteTemp);
        }
    }

    /// <summary>
    /// "Loop fixer": makes a clip that loops with no jump.
    /// Crossfade blends the last moment into the first. Ping-pong plays the clip forward and then backward.
    /// </summary>
    public static async Task<string> MakeLoopAsync(string input, LoopStyle style, IProgress<double>? progress, CancellationToken cancel)
    {
        var info = await ProbeAsync(input, cancel);
        if (info.Duration is not double duration || duration < 1)
            throw new InvalidOperationException("This clip is too short (or its length is unknown) to make a loop.");

        Directory.CreateDirectory(OutputFolder);
        string output = Path.Combine(OutputFolder, $"{UniqueName(input)}-{(style == LoopStyle.Crossfade ? "crossfade" : "pingpong")}.mp4");
        string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        string fps = FpsText(Math.Min(30, info.Fps ?? 30));
        string filter;
        double outputLength;
        if (style == LoopStyle.Crossfade)
        {
            // Take a "fade" piece from the start, and blend it over the end of the rest.
            double fade = Math.Min(1.0, duration / 4);
            filter = $"[0:v]fps={fps},format=yuv420p,split[a][b];" +
                     $"[a]trim=start={F(fade)},setpts=PTS-STARTPTS[rest];" +
                     $"[b]trim=end={F(fade)},setpts=PTS-STARTPTS[start];" +
                     $"[rest][start]xfade=transition=fade:duration={F(fade)}:offset={F(duration - 2 * fade)}[out]";
            outputLength = duration - fade;
        }
        else
        {
            // Playing backward means FFmpeg must hold every picture of the clip in memory at once.
            // So we shrink the pictures until they fit in about 1 GB, and say no to clips that are far too long.
            var (width, height) = PingPongSize(info.Width, info.Height, duration * Math.Min(30, info.Fps ?? 30));
            // Pictures f0..fN go forward. Going backward we skip the last one (fN) and the first one (f0),
            // because they were just shown, or will be shown again when the loop starts over.
            // That way no picture shows twice in a row, so the turn-around has no hiccup.
            filter = $"[0:v]fps={fps},scale={width}:{height},format=yuv420p,split[a][b];" +
                     "[b]trim=start_frame=1,setpts=PTS-STARTPTS,reverse,trim=start_frame=1,setpts=PTS-STARTPTS[r];" +
                     "[a][r]concat=n=2:v=1:a=0[out]";
            outputLength = duration * 2;
        }
        var temp = TempNameFor(output); // see OptimizeAsync: make it under a temporary name, check it, then rename
        try
        {
            await RunAsync($"-y -i \"{input}\" -filter_complex \"{filter}\" -map \"[out]\" -an " +
                           "-c:v libx264 -preset slow -crf 20 -pix_fmt yuv420p -movflags +faststart " + $"\"{temp}\"",
                outputLength, progress, cancel);
            await CheckOutputAsync(temp, cancel);
            return MoveIntoPlace(temp, output);
        }
        finally { DeleteQuietly(temp); }
    }

    // ---------------- Making files safely ----------------

    /// <summary>A temporary name next to the real one, like "clip-optimized.partial-1a2b3c4d.mp4".</summary>
    public static string TempNameFor(string finalPath) =>
        Path.Combine(Path.GetDirectoryName(finalPath)!,
            $"{Path.GetFileNameWithoutExtension(finalPath)}.partial-{Guid.NewGuid().ToString("N")[..8]}{Path.GetExtension(finalPath)}");

    /// <summary>Checks a new file is a real, playable video: it is not empty, and FFmpeg finds a picture and a length in it.</summary>
    private static async Task CheckOutputAsync(string file, CancellationToken cancel)
    {
        if (!File.Exists(file) || new FileInfo(file).Length == 0)
            throw new InvalidOperationException("FFmpeg finished but made no file.");
        var info = await ProbeAsync(file, cancel);
        if (info.Duration is not > 0) throw new InvalidOperationException("FFmpeg made a file, but it has no length. It was not used.");
    }

    /// <summary>
    /// Gives the finished temporary file its real name. If the old copy with that name is in use right now
    /// (for example, it is playing), the new one gets a slightly different name instead, so nothing breaks.
    /// </summary>
    /// <returns>Where the finished file is.</returns>
    public static string MoveIntoPlace(string tempFile, string finalPath)
    {
        try
        {
            File.Move(tempFile, finalPath, overwrite: true);
            return finalPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            for (int n = 2; n < 100; n++)
            {
                var other = Path.Combine(Path.GetDirectoryName(finalPath)!,
                    $"{Path.GetFileNameWithoutExtension(finalPath)}-{n}{Path.GetExtension(finalPath)}");
                if (File.Exists(other)) continue;
                File.Move(tempFile, other);
                Log.Info($"{Path.GetFileName(finalPath)} was in use, so the new copy is called {Path.GetFileName(other)}.");
                return other;
            }
            throw;
        }
    }

    private static void DeleteQuietly(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception ex) { Log.Error("Deleting a temporary file", ex); }
    }

    // ---------------- Helpers ----------------

    private sealed record MediaInfo(int Width, int Height, double? Duration, double? Fps);

    /// <summary>Asks FFmpeg how big and how long the clip is.</summary>
    private static async Task<MediaInfo> ProbeAsync(string input, CancellationToken cancel)
    {
        // "ffmpeg -i file" with nothing else prints facts about the file, then stops with an error. That's normal.
        var text = await RunRawAsync($"-hide_banner -i \"{input}\"", null, null, cancel, allowFailure: true);
        var size = Regex.Match(text, @"Video:.*?, (\d{2,5})x(\d{2,5})");
        if (!size.Success) throw new InvalidOperationException("FFmpeg could not find a picture in this file.");
        var length = Regex.Match(text, @"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)");
        double? duration = length.Success
            ? int.Parse(length.Groups[1].Value) * 3600 + int.Parse(length.Groups[2].Value) * 60 +
              double.Parse(length.Groups[3].Value, CultureInfo.InvariantCulture)
            : null;
        int width = int.Parse(size.Groups[1].Value), height = int.Parse(size.Groups[2].Value);

        // Phones often save a standing-up video lying down (for example 1920x1080) plus a note: "turn me 90°".
        // FFmpeg follows that note and stands the picture up, so we must swap width and height too,
        // or the video gets squashed. FFmpeg prints the note as "rotation of -90.00 degrees" (newer)
        // or "rotate : 90" (older).
        var turn = Regex.Match(text, @"rotation of (-?\d+(?:\.\d+)?) degrees|rotate\s*:\s*(-?\d+)");
        if (turn.Success)
        {
            var value = turn.Groups[1].Success ? turn.Groups[1].Value : turn.Groups[2].Value;
            int degrees = (int)Math.Round(double.Parse(value, CultureInfo.InvariantCulture));
            if (Math.Abs(degrees) % 180 == 90) (width, height) = (height, width);
        }

        // How many pictures a second, like "29.97 fps". GIFs and some files don't say; then we guess later.
        var rate = Regex.Match(text, @"Video:.*?, (\d+(?:\.\d+)?) fps");
        double? fps = rate.Success ? double.Parse(rate.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        if (fps is <= 0 or > 240) fps = null;

        return new MediaInfo(width, height, duration, fps);
    }

    /// <summary>
    /// Picks a picture size for a ping-pong loop so all its pictures fit in about 1 GB of memory.
    /// Each picture needs width × height × 1.5 bytes, and FFmpeg needs some extra room on top.
    /// </summary>
    private static (int Width, int Height) PingPongSize(int width, int height, double pictureCount)
    {
        const double MemoryBudget = 1024.0 * 1024 * 1024;
        const double BytesPerDot = 1.5 * 1.3; // the picture itself, plus extra room for FFmpeg
        double maxDots = MemoryBudget / (Math.Max(1, pictureCount) * BytesPerDot);
        double scale = Math.Min(1.0, Math.Sqrt(maxDots / ((double)width * height)));
        int newWidth = Even(width * scale), newHeight = Even(height * scale);
        if (Math.Min(newWidth, newHeight) < 360)
            throw new InvalidOperationException(
                "This clip is too long to play backward without using a lot of memory. " +
                "Trim it to 20 seconds or less first (for example with LosslessCut), or use the crossfade loop instead.");
        return (newWidth, newHeight);
    }

    private static string FpsText(double fps) => fps.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// The smallest size that still fills the screen, keeping the clip's shape.
    /// We never make a clip bigger than it already is (that would only add blur and weight).
    /// </summary>
    private static (int Width, int Height) CoverSize(int width, int height, int screenWidth, int screenHeight)
    {
        double scale = Math.Min(1.0, Math.Max((double)screenWidth / width, (double)screenHeight / height));
        return (Even(width * scale), Even(height * scale));
    }

    // Video makers like even numbers for width and height.
    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);

    /// <summary>
    /// A file name for a copy, like "IMG_0001-3fa2c19b". The short code at the end comes from the
    /// full path of the original, so two different files that are both called IMG_0001 never share a copy.
    /// </summary>
    public static string UniqueName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        return $"{name}-{ShortCode(path)}";
    }

    /// <summary>8 letters and numbers made from the full path. Same path, same code. Different path, different code.</summary>
    public static string ShortCode(string path)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    private static IProgress<double>? Part(IProgress<double>? progress, double from, double to) =>
        progress is null ? null : new Progress<double>(p => progress.Report(from + (to - from) * p));

    private static Task RunAsync(string arguments, double? duration, IProgress<double>? progress, CancellationToken cancel) =>
        RunRawAsync("-hide_banner " + arguments, duration, progress, cancel, allowFailure: false);

    private static async Task<string> RunRawAsync(string arguments, double? duration, IProgress<double>? progress,
        CancellationToken cancel, bool allowFailure)
    {
        var ffmpeg = FfmpegPath ?? throw new InvalidOperationException(
            "FFmpeg is not installed. Install it with:  winget install Gyan.FFmpeg  and then restart DriftWall.");

        var start = new ProcessStartInfo(ffmpeg, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true, // FFmpeg tells how it's doing on this channel
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = new Process { StartInfo = start };
        var log = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (log) log.AppendLine(e.Data);
            // Lines look like "... time=00:00:04.20 ...". That tells us how far along it is.
            var time = Regex.Match(e.Data, @"time=(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (time.Success && duration is > 0 && progress is not null)
            {
                double seconds = int.Parse(time.Groups[1].Value) * 3600 + int.Parse(time.Groups[2].Value) * 60 +
                                 double.Parse(time.Groups[3].Value, CultureInfo.InvariantCulture);
                progress.Report(Math.Clamp(seconds / duration.Value, 0, 1));
            }
        };
        process.Start();
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        try { await process.WaitForExitAsync(cancel); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        process.WaitForExit(); // let the last lines of text arrive

        string text;
        lock (log) text = log.ToString();
        if (process.ExitCode != 0 && !allowFailure)
        {
            var lastLines = string.Join("\n", text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(4));
            throw new InvalidOperationException("FFmpeg could not finish:\n" + lastLines);
        }
        progress?.Report(1);
        return text;
    }
}
