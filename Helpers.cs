using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DriftWall;

/// <summary>
/// Measures how hard a wallpaper makes your computer work, then gives it a simple label.
/// </summary>
public static class CostMeter
{
    public static async Task<(string Label, string Details)> MeasureAsync(TimeSpan howLong)
    {
        using var me = Process.GetCurrentProcess();
        me.Refresh();
        var cpuBefore = me.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        long biggestMemory = 0;

        // Look every half second and remember the most memory we saw.
        while (clock.Elapsed < howLong)
        {
            await Task.Delay(500);
            me.Refresh();
            biggestMemory = Math.Max(biggestMemory, me.PrivateMemorySize64);
        }
        me.Refresh();
        double cpuPercent = (me.TotalProcessorTime - cpuBefore).TotalMilliseconds / clock.Elapsed.TotalMilliseconds
                            / Environment.ProcessorCount * 100;
        long memoryMb = biggestMemory / (1024 * 1024);

        string label = cpuPercent < 2 && memoryMb < 300 ? "Light"
                     : cpuPercent < 8 && memoryMb < 700 ? "Medium"
                     : "Heavy";
        string details = $"Processor: {cpuPercent:0.0}% · Memory: {memoryMb} MB · measured {DateTime.Now:d MMM yyyy}. " +
                         "(Work done by the graphics chip is not counted.)";
        return (label, details);
    }
}

/// <summary>
/// Gets small preview pictures of files, the same ones File Explorer shows.
/// Windows makes them for us; we just ask nicely, one at a time, on a helper thread.
/// </summary>
public static class Thumbnails
{
    private static readonly BlockingCollection<Action> Jobs = [];

    static Thumbnails()
    {
        var worker = new Thread(() => { foreach (var job in Jobs.GetConsumingEnumerable()) job(); })
        { IsBackground = true, Name = "DriftWall thumbnails" };
        worker.SetApartmentState(ApartmentState.STA); // Windows' picture helpers like this kind of thread
        worker.Start();
    }

    public static Task<BitmapSource?> GetAsync(string path, int size)
    {
        var done = new TaskCompletionSource<BitmapSource?>();
        Jobs.Add(() =>
        {
            try { done.SetResult(File.Exists(path) ? Make(path, size) : null); }
            catch { done.SetResult(null); }
        });
        return done.Task;
    }

    private static BitmapSource? Make(string path, int size)
    {
        var id = typeof(IShellItemImageFactory).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var factory);
        if (factory.GetImage(new SIZE { cx = size, cy = size }, 0, out var hBitmap) != 0 || hBitmap == IntPtr.Zero) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { NativeMethods.DeleteObject(hBitmap); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid id,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
}

/// <summary>
/// Packs: a .zip with a wallpaper, how it should look, and who made it.
/// There is no shop, so packs are how people share wallpapers (on GitHub, Reddit, Discord...).
/// </summary>
public static class Packs
{
    public const string DialogFilter = "DriftWall pack (*.zip)|*.zip";
    private const string InfoFile = "driftwall-pack.json";

    private sealed record PackInfo(string Name, string File, string? Credit, string? License, string? SourceUrl, FitMode Fit);

    public static void Export(LibraryEntry entry, string zipPath, FitMode fit)
    {
        if (!File.Exists(entry.Path)) throw new FileNotFoundException("The wallpaper file is missing.", entry.Path);
        if (File.Exists(zipPath)) File.Delete(zipPath);

        var fileName = Path.GetFileName(entry.Path);
        var info = new PackInfo(Path.GetFileNameWithoutExtension(entry.Path), fileName, entry.Credit, entry.License, entry.SourceUrl, fit);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        zip.CreateEntryFromFile(entry.Path, fileName, CompressionLevel.NoCompression); // videos are already squeezed
        using (var writer = new StreamWriter(zip.CreateEntry(InfoFile).Open()))
            writer.Write(JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        using (var writer = new StreamWriter(zip.CreateEntry("CREDITS.txt").Open()))
            writer.Write($"Wallpaper: {info.Name}\nMade by: {entry.Credit ?? "(not given)"}\n" +
                         $"License: {entry.License ?? "(not given)"}\nSource: {entry.SourceUrl ?? "(not given)"}\n\n" +
                         "Shared with DriftWall. Please respect the license above.\n");
    }

    /// <summary>Opens a pack, copies its wallpaper into DriftWall's folder, and returns it as a library entry.</summary>
    public static (LibraryEntry Entry, FitMode Fit) Import(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var infoEntry = zip.GetEntry(InfoFile) ?? throw new InvalidDataException("This .zip is not a DriftWall pack.");
        PackInfo info;
        using (var stream = infoEntry.Open())
            info = JsonSerializer.Deserialize<PackInfo>(stream) ?? throw new InvalidDataException("The pack's info file is broken.");

        // Only take the plain file name, so a sneaky pack can't write files anywhere else.
        var fileName = Path.GetFileName(info.File);
        if (!MediaFiles.IsMedia(fileName)) throw new InvalidDataException("The pack does not hold a GIF or video.");
        var media = zip.GetEntry(info.File) ?? zip.Entries.FirstOrDefault(e => e.Name == fileName)
                    ?? throw new InvalidDataException("The wallpaper file is missing from the pack.");

        // A folder name with a short code from the pack's full path, so two packs with the same name don't mix.
        var folder = Path.Combine(SettingsStore.DataFolder, "packs", MediaTools.UniqueName(zipPath));
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, fileName);
        media.ExtractToFile(target, overwrite: true);
        return (new LibraryEntry { Path = target, Credit = info.Credit, License = info.License, SourceUrl = info.SourceUrl }, info.Fit);
    }
}

/// <summary>
/// Works out sunrise and sunset from where you are on Earth (latitude and longitude).
/// No internet needed: it is just math about how the Earth goes around the Sun.
/// </summary>
public static class SunTimes
{
    /// <returns>Sunrise and sunset in your local time. Null means the sun stays up (or down) all day.</returns>
    public static (DateTime? Sunrise, DateTime? Sunset) For(DateTime day, double latitude, double longitude)
    {
        double Rad(double d) => d * Math.PI / 180;
        double Deg(double r) => r * 180 / Math.PI;

        // Days since 1 January 2000, at noon.
        double n = Math.Round((day.Date - new DateTime(2000, 1, 1)).TotalDays) + 0.0008;
        double meanNoon = n - longitude / 360;
        double anomaly = (357.5291 + 0.98560028 * meanNoon) % 360;
        double center = 1.9148 * Math.Sin(Rad(anomaly)) + 0.02 * Math.Sin(Rad(2 * anomaly)) + 0.0003 * Math.Sin(Rad(3 * anomaly));
        double sunLongitude = (anomaly + center + 180 + 102.9372) % 360;
        double noon = 2451545.0 + meanNoon + 0.0053 * Math.Sin(Rad(anomaly)) - 0.0069 * Math.Sin(Rad(2 * sunLongitude));
        double tilt = Math.Asin(Math.Sin(Rad(sunLongitude)) * Math.Sin(Rad(23.4397)));
        double cosHour = (Math.Sin(Rad(-0.833)) - Math.Sin(Rad(latitude)) * Math.Sin(tilt)) / (Math.Cos(Rad(latitude)) * Math.Cos(tilt));
        if (cosHour < -1 || cosHour > 1) return (null, null);

        double hour = Deg(Math.Acos(cosHour));
        DateTime FromJulian(double j) => new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(j - 2451545.0).ToLocalTime();
        return (FromJulian(noon - hour / 360), FromJulian(noon + hour / 360));
    }

    /// <summary>True if it is daytime right now.</summary>
    public static bool IsDay(AppSettings s, DateTime now)
    {
        if (s.Latitude is double lat && s.Longitude is double lon)
        {
            var (rise, set) = For(now, lat, lon);
            if (rise is null || set is null)
            {
                // The sun stays up all day in summer near the poles, and stays down in winter.
                bool summer = (lat >= 0) == (now.Month is >= 4 and <= 9);
                return summer;
            }
            return now >= rise && now < set;
        }
        var dayStarts = TimeSpan.TryParse(s.DayStarts, out var d) ? d : new TimeSpan(7, 0, 0);
        var nightStarts = TimeSpan.TryParse(s.NightStarts, out var nt) ? nt : new TimeSpan(19, 0, 0);
        var time = now.TimeOfDay;
        return dayStarts <= nightStarts ? time >= dayStarts && time < nightStarts : time >= dayStarts || time < nightStarts;
    }
}

/// <summary>Keeps an eye on folders. When a new GIF or video shows up there, it tells us.</summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dispatcher _dispatcher;
    public event Action<string>? FileAppeared;

    public FolderWatcher(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public void Watch(IEnumerable<string> folders)
    {
        Dispose();
        foreach (var folder in folders.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = false, EnableRaisingEvents = true };
            watcher.Created += (_, e) => Tell(e.FullPath);
            watcher.Renamed += (_, e) => Tell(e.FullPath);
            _watchers.Add(watcher);
        }
    }

    /// <summary>All GIFs and videos already in the folders.</summary>
    public static IEnumerable<string> ScanNow(IEnumerable<string> folders) =>
        folders.Where(Directory.Exists).SelectMany(f =>
        {
            try { return Directory.EnumerateFiles(f).Where(MediaFiles.IsMedia).ToList(); }
            catch { return []; }
        });

    private void Tell(string path)
    {
        if (!MediaFiles.IsMedia(path)) return;
        // A big video can take a while to copy in. Wait until it's finished, then tell.
        _ = Task.Run(async () =>
        {
            if (await WaitUntilCopied(path)) await _dispatcher.BeginInvoke(() => FileAppeared?.Invoke(path));
        });
    }

    /// <summary>
    /// Waits until nobody is writing the file any more: we can open it all by ourselves,
    /// and its size stopped growing. Gives up after 30 minutes, or if the file goes away.
    /// </summary>
    private static async Task<bool> WaitUntilCopied(string path)
    {
        long lastSize = -1;
        var giveUp = DateTime.Now.AddMinutes(30);
        while (DateTime.Now < giveUp)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (!File.Exists(path)) return false;
            try
            {
                // FileShare.None: this only works if no other program has the file open.
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                long size = new FileInfo(path).Length;
                if (size > 0 && size == lastSize) return true;
                lastSize = size;
            }
            catch (IOException) { /* still being copied; try again soon */ }
            catch (UnauthorizedAccessException) { return false; }
        }
        return false;
    }

    public void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }
}
