using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
    /// <param name="stillPlaying">Asked every half second. If the wallpaper stops playing during the test
    /// (for example, a window gets maximized and it rests), the numbers would be wrong, so we stop and say so.</param>
    /// <param name="cancel">Pressing Cancel stops the test right away.</param>
    public static async Task<(string Label, string Details)> MeasureAsync(TimeSpan howLong, Func<bool> stillPlaying, CancellationToken cancel)
    {
        using var me = Process.GetCurrentProcess();
        me.Refresh();
        var cpuBefore = me.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        long biggestMemory = 0;

        // Look every half second and remember the most memory we saw.
        while (clock.Elapsed < howLong)
        {
            await Task.Delay(500, cancel);
            if (!stillPlaying())
                throw new InvalidOperationException("The wallpaper stopped or rested during the test (for example, a window covered it), " +
                                                    "so the numbers would be wrong. Show the desktop and try again.");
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

/// <summary>Keeps an eye on folders. When a new GIF or video shows up there, it tells us.</summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dispatcher _dispatcher;
    public event Action<string>? FileAppeared;
    /// <summary>Some news about a folder got lost, so everything in it should be looked at again.</summary>
    public event Action<string>? FolderNeedsRescan;

    public FolderWatcher(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public void Watch(IEnumerable<string> folders)
    {
        Dispose();
        foreach (var folder in folders.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = 64 * 1024, // room for more news at once (the most Windows allows), so less gets lost
            };
            watcher.Created += (_, e) => Tell(e.FullPath);
            watcher.Renamed += (_, e) => Tell(e.FullPath);
            // Windows says "too much happened at once, I lost some of it" (or the folder went away for a moment).
            // We can't know which files we missed, so we just look through the whole folder again.
            watcher.Error += (_, e) =>
            {
                Log.Error("Watching " + folder, e.GetException());
                _dispatcher.BeginInvoke(() => FolderNeedsRescan?.Invoke(folder));
            };
            watcher.EnableRaisingEvents = true;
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
