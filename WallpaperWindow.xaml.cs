using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>
/// One wallpaper window. It covers one screen, or all screens at once.
/// It plays a GIF or a video, behind the desktop icons.
/// </summary>
public partial class WallpaperWindow : Window
{
    private readonly DispatcherTimer _gifTimer = new();
    private readonly List<GifFrame> _frames = [];
    private int _frameIndex;
    private bool _isPaused;
    private bool _closed;
    private readonly bool _smoothLoops;
    private readonly bool _useMpv;
    private FitMode _fit;
    private IntPtr _handle;
    private IntPtr _holder; // the plain window we sit inside on the new (24H2+) desktop, see DesktopLayer
    private MpvPlayer? _mpv;
    private string? _gifKey; // which shared set of GIF pictures we are using

    // The two video players. "Front" is the one you see; "back" waits at the start, ready to take over.
    private MediaElement _front;
    private MediaElement _back;

    public string FilePath { get; }
    /// <summary>The part of the screen this window covers, in real pixels.</summary>
    public RECT Area { get; private set; }
    /// <summary>True once the window is behind the desktop icons.</summary>
    public bool Attached { get; private set; }
    public bool UsesMpv => _mpv is not null;
    /// <summary>
    /// How big to make GIF pictures. Windows showing the same GIF get the same size,
    /// so they can share one set of pictures. If not set, the window's own size is used.
    /// </summary>
    public (int Width, int Height)? GifSize { get; set; }

    /// <summary>How much memory this window's GIF pictures may use. WallpaperService shares the overall limit between GIFs.</summary>
    public long GifMemoryBudget { get; set; } = GifComposer.DefaultMemoryBudget;

    /// <summary>Why this wallpaper can't play, or null if it is fine. WallpaperService shows it in the status line.</summary>
    public string? Problem { get; private set; }
    /// <summary>Happens when this wallpaper finds out it can't play.</summary>
    public event Action? ProblemChanged;

    private bool IsGif => Path.GetExtension(FilePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    public WallpaperWindow(string path, RECT area, FitMode fit, bool smoothLoops, bool useMpv)
    {
        InitializeComponent();
        FilePath = path;
        Area = area;
        _fit = fit;
        _smoothLoops = smoothLoops;
        _useMpv = useMpv;
        _front = VideoA;
        _back = VideoB;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ApplyStretch();
        _gifTimer.Tick += GifTimer_Tick;
        Loaded += (_, _) => LoadWallpaper();
    }

    /// <summary>
    /// Makes the window without showing it, then tucks it behind the icons.
    /// We only show it if that worked, so it never pops up on top of your desktop by mistake.
    /// </summary>
    public bool AttachAndShow()
    {
        _handle = new WindowInteropHelper(this).EnsureHandle();
        Attached = DesktopLayer.Attach(_handle, Area);
        if (!Attached) return false;
        _holder = DesktopLayer.HolderOf(_handle); // remember it, so we can throw it away when we close
        Show();
        // Showing a window can move it a little. Put it back exactly where it belongs.
        DesktopLayer.Reposition(_handle, Area);
        return true;
    }

    public void MoveTo(RECT area)
    {
        Area = area;
        if (_handle != IntPtr.Zero) DesktopLayer.Reposition(_handle, area);
    }

    public void SetPaused(bool paused)
    {
        if (_isPaused == paused) return;
        _isPaused = paused;
        if (_mpv is not null) _mpv.SetPaused(paused);
        else if (IsGif)
        {
            if (paused) _gifTimer.Stop(); else ScheduleGifFrame();
        }
        else if (_front.Source is not null)
        {
            if (paused) _front.Pause(); else _front.Play();
        }
    }

    public void SetFit(FitMode fit)
    {
        _fit = fit;
        ApplyStretch();
        _mpv?.SetFit(fit);
    }

    private void ApplyStretch()
    {
        var stretch = _fit switch
        {
            FitMode.Fit => Stretch.Uniform,
            FitMode.Stretch => Stretch.Fill,
            FitMode.Center => Stretch.None,
            _ => Stretch.UniformToFill,
        };
        VideoA.Stretch = VideoB.Stretch = GifImage.Stretch = stretch;
    }

    private void LoadWallpaper()
    {
        try
        {
            if (_useMpv) StartMpv();
            else LoadWithWindowsPlayer();
        }
        catch (Exception ex)
        {
            Log.Error("Loading wallpaper " + FilePath, ex);
            ShowError($"Unable to load this wallpaper.\n{ex.Message}");
        }
    }

    private void LoadWithWindowsPlayer()
    {
        if (IsGif) _ = LoadGifAsync();
        else LoadVideo();
    }

    private void StartMpv()
    {
        var player = new MpvPlayer(FilePath, _fit, _isPaused);
        // If mpv does not work, that's OK: we take it away and use the Windows player instead.
        player.Failed += () =>
        {
            if (_closed || _mpv != player) return;
            Root.Children.Remove(player);
            player.Dispose();
            _mpv = null;
            LoadWithWindowsPlayer();
        };
        _mpv = player;
        Root.Children.Insert(0, player);
    }

    // ---------------- Video ----------------

    private void LoadVideo()
    {
        var uri = new Uri(FilePath, UriKind.Absolute);
        _front.Visibility = Visibility.Visible;
        _front.Source = uri;
        // The player does not open the file until we press Play (or Pause).
        if (_isPaused) _front.Pause(); else _front.Play();

        if (_smoothLoops)
        {
            // Get the second player ready at the very start, hidden.
            _back.Visibility = Visibility.Hidden;
            _back.Source = uri;
            _back.Pause();
        }
    }

    private void Video_MediaOpened(object sender, RoutedEventArgs e)
    {
        var player = (MediaElement)sender;
        player.Position = TimeSpan.Zero;
        if (player == _front && !_isPaused) player.Play();
        else player.Pause();
    }

    private void Video_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (sender != _front) return;

        if (_smoothLoops && _back.Source is not null)
        {
            // Swap: the waiting player is already at the start, so we just show it and press Play.
            var finished = _front;
            _front = _back;
            _back = finished;
            _front.Visibility = Visibility.Visible;
            if (!_isPaused) _front.Play();
            finished.Visibility = Visibility.Hidden;
            finished.Pause();
            finished.Position = TimeSpan.Zero; // rewind it, so it is ready for next time
        }
        else
        {
            _front.Position = TimeSpan.Zero;
            if (!_isPaused) _front.Play();
        }
    }

    private void Video_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender != _front) { _back.Source = null; return; } // the helper player failing is not a big deal
        Log.Error("Playing video " + FilePath, e.ErrorException ?? new Exception("unknown video error"));
        ShowError("Windows could not play this video. MP4 with H.264 video works best.\n" +
                  "Tip: use \"Optimize for my PC\" in DriftWall to convert it, or add libmpv-2.dll to play more formats.\n\n" +
                  (e.ErrorException?.Message ?? "Unknown video error."));
    }

    // ---------------- GIF ----------------

    private async Task LoadGifAsync()
    {
        var (maxWidth, maxHeight) = GifSize ?? (Area.Width, Area.Height);
        maxWidth = Math.Max(1, maxWidth);
        maxHeight = Math.Max(1, maxHeight);
        var path = FilePath;
        long budget = GifMemoryBudget;
        List<GifFrame> frames;
        try
        {
            // If another window already made these pictures, we share them instead of making them again.
            _gifKey = GifCache.KeyFor(path, maxWidth, maxHeight, budget);
            // Building all the GIF pictures takes a while, so we do it on a helper thread.
            // That way DriftWall does not freeze while it works.
            frames = await GifCache.Acquire(_gifKey, cancel => RunOnHelperThread(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0) throw new InvalidDataException("The GIF has no frames.");
                return GifComposer.Compose(decoder, maxWidth, maxHeight, budget, cancel).ToList();
            }));
        }
        catch (OperationCanceledException) { return; } // nobody needs it any more (you picked something else)
        catch (Exception ex)
        {
            Log.Error("Loading GIF " + path, ex);
            if (!_closed) ShowError($"Unable to load this GIF.\n{ex.Message}");
            return;
        }
        if (_closed) return;

        _frames.AddRange(frames);
        GifImage.Visibility = Visibility.Visible;
        _frameIndex = 0;
        GifImage.Source = _frames[0].Image;
        ScheduleGifFrame();
    }

    private void ScheduleGifFrame()
    {
        if (_isPaused || _frames.Count < 2) return;
        _gifTimer.Stop();
        _gifTimer.Interval = _frames[_frameIndex].Delay;
        _gifTimer.Start();
    }

    private void GifTimer_Tick(object? sender, EventArgs e)
    {
        _gifTimer.Stop();
        if (_frames.Count == 0 || _isPaused) return;
        _frameIndex = (_frameIndex + 1) % _frames.Count;
        GifImage.Source = _frames[_frameIndex].Image;
        ScheduleGifFrame();
    }

    private static Task<T> RunOnHelperThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>();
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception ex) { done.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        })
        { IsBackground = true, Name = "DriftWall GIF loader" };
        thread.SetApartmentState(ApartmentState.STA); // picture tools in Windows like this kind of thread
        thread.Start();
        return done.Task;
    }

    // ---------------- Taking a picture of what is on screen ----------------

    /// <summary>Takes a picture of what the wallpaper shows right now, or null if we can't.</summary>
    public BitmapSource? CaptureFrame()
    {
        try
        {
            if (_mpv is not null)
            {
                var file = Path.Combine(Path.GetTempPath(), $"driftwall-frame-{Guid.NewGuid():N}.png");
                if (!_mpv.SaveFrame(file) || !File.Exists(file)) return null;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad; // read it all now, so we can delete the file
                image.UriSource = new Uri(file);
                image.EndInit();
                image.Freeze();
                File.Delete(file);
                return image;
            }

            int width = Math.Max(1, Area.Width), height = Math.Max(1, Area.Height);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawRectangle(new VisualBrush(Root) { Stretch = Stretch.Fill }, null, new Rect(0, 0, width, height));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            Log.Error("Taking a picture of the wallpaper", ex);
            return null;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorOverlay.Visibility = Visibility.Visible;
        // Also tell WallpaperService, so the status line doesn't keep saying "Playing" when it isn't.
        Problem = message.Split('\n')[0];
        ProblemChanged?.Invoke();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _gifTimer.Stop();
        foreach (var player in new[] { VideoA, VideoB })
        {
            player.Stop();
            player.Close();
        }
        _mpv?.Dispose();
        if (_gifKey is not null) GifCache.Release(_gifKey); // let the shared pictures go if no one else uses them
        _frames.Clear();
        GifImage.Source = null;
        base.OnClosed(e);
        DesktopLayer.RemoveHolder(_holder); // our window is gone, so its empty holder can go too
        _holder = IntPtr.Zero;
    }
}
