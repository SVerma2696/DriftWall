using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>
/// The boss of the wallpaper windows. It decides which windows exist, on which screens,
/// what they play, and when they should rest.
/// </summary>
public sealed class WallpaperService
{
    public static WallpaperService Current { get; } = new();

    private const string SpanKey = "*all screens*";

    // One plan line = "play this file, on this screen, in this spot".
    private sealed record PlanItem(string Key, string FilePath, RECT Area, IntPtr Monitor);

    private readonly Dictionary<string, (WallpaperWindow Window, PlanItem Item)> _windows = [];
    private readonly DispatcherTimer _retryTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int _retries;
    private AppSettings _settings = new();
    private PauseWatcher? _watcher;
    private bool _running;     // the user wants a wallpaper on
    private bool _manualPause; // the user pressed Pause
    private bool _unloaded;    // closed for now (locked or screen off), will come back

    public bool IsRunning => _running;
    public bool IsPaused => _manualPause;
    /// <summary>A short sentence that says what the wallpaper is doing.</summary>
    public string Status { get; private set; } = "No wallpaper set";
    public event Action? StateChanged;

    private WallpaperService()
    {
        _retryTimer.Tick += (_, _) => Retry();
    }

    internal void Initialize(AppSettings settings, PauseWatcher watcher)
    {
        _settings = settings;
        _watcher = watcher;
        watcher.Changed += OnConditionsChanged;
        watcher.ScreensChanged += () => { if (_running && !_unloaded) Rebuild(); };
    }

    /// <summary>
    /// Starts (or restarts) the wallpaper from what the settings say.
    /// Returns false if the desktop wasn't ready. DriftWall then keeps trying by itself for a minute.
    /// </summary>
    public bool Play()
    {
        _running = true;
        _manualPause = false;
        _unloaded = false;
        return Rebuild();
    }

    /// <summary>Turns the wallpaper off.</summary>
    public void Stop()
    {
        if (_running && _settings.SetStaticWallpaperWhenStopped) LeaveStillPicture();
        _running = false;
        _manualPause = false;
        _unloaded = false;
        _retryTimer.Stop();
        CloseAll();
        SetStatus("No wallpaper set");
    }

    /// <summary>Called when DriftWall quits.</summary>
    public void Shutdown()
    {
        if (_running && _settings.SetStaticWallpaperWhenStopped) LeaveStillPicture();
        _retryTimer.Stop();
        CloseAll();
    }

    public void TogglePause()
    {
        _manualPause = !_manualPause;
        UpdatePauses();
    }

    /// <summary>Settings changed. Change only what needs changing.</summary>
    public void SettingsChanged(bool restartPlayers = false)
    {
        if (!_running) return;
        foreach (var (window, _) in _windows.Values) window.SetFit(_settings.Fit);
        if (restartPlayers || PlanChanged()) Rebuild();
        else OnConditionsChanged();
    }

    /// <summary>The files that are on screen right now.</summary>
    public IEnumerable<string> PlayingFiles => _windows.Values.Select(w => w.Item.FilePath);

    // ---------------- Making the windows ----------------

    private List<PlanItem> MakePlan()
    {
        var plan = new List<PlanItem>();
        if (_settings.Mode == ScreenMode.Span)
        {
            if (Resolve(_settings.ActivePath) is { } file)
                plan.Add(new PlanItem(SpanKey, file, Monitors.VirtualScreen(), IntPtr.Zero));
        }
        else
        {
            foreach (var screen in Monitors.All())
                if (_settings.ScreenPaths.TryGetValue(screen.DeviceName, out var path) && Resolve(path) is { } file)
                    plan.Add(new PlanItem(screen.DeviceName, file, screen.Bounds, screen.Handle));
        }
        return plan;
    }

    /// <summary>
    /// Picks which copy of a wallpaper to play: the optimized copy if there is one,
    /// or the extra-light copy when on battery. Returns null if no copy exists.
    /// </summary>
    private string? Resolve(string? path)
    {
        if (path is null) return null;
        var entry = _settings.Find(path);
        if (entry is not null)
        {
            if (_settings.UseLiteCopyOnBattery && PowerState.Read().OnBattery && File.Exists(entry.LitePath)) return entry.LitePath;
            if (File.Exists(entry.OptimizedPath)) return entry.OptimizedPath;
        }
        return File.Exists(path) ? path : null;
    }

    private bool PlanChanged()
    {
        var plan = MakePlan();
        if (plan.Count != _windows.Count) return true;
        foreach (var item in plan)
            if (!_windows.TryGetValue(item.Key, out var current) || current.Item != item) return true;
        return false;
    }

    private bool Rebuild()
    {
        _retryTimer.Stop();
        CloseAll();
        if (!_running) { SetStatus("No wallpaper set"); return true; }
        if (_unloaded) { UpdatePauses(); return true; }

        var plan = MakePlan();
        if (plan.Count == 0)
        {
            SetStatus("The wallpaper file is missing. Is the drive plugged in?");
            return true;
        }

        DesktopLayer.Problem = null;
        bool useMpv = _settings.Engine != VideoEngine.Windows && MpvPlayer.IsAvailable;
        // The GIF memory limit is for ALL GIFs together. Different GIFs on different screens share it.
        // (The same GIF on several screens is only kept once, so it counts once.)
        int differentGifs = plan.Select(p => p.FilePath)
            .Where(f => Path.GetExtension(f).Equals(".gif", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        long gifBudget = Math.Max(32L * 1024 * 1024, Math.Clamp(_settings.GifMemoryLimitMb, 64, 4096) * 1024L * 1024 / Math.Max(1, differentGifs));
        foreach (var item in plan)
        {
            var window = new WallpaperWindow(item.FilePath, item.Area, _settings.Fit, _settings.SmoothLoops, useMpv)
            {
                // Every window showing this file makes GIF pictures the same size (the biggest one needed),
                // so they can share one set and use the memory only once.
                GifSize = (plan.Where(p => p.FilePath == item.FilePath).Max(p => p.Area.Width),
                           plan.Where(p => p.FilePath == item.FilePath).Max(p => p.Area.Height)),
                GifMemoryBudget = gifBudget,
            };
            window.ProblemChanged += UpdatePauses; // so the status line can say it can't play
            if (!window.AttachAndShow())
            {
                // The desktop is not ready (this happens right after you sign in). Try again soon.
                window.Close();
                CloseAll();
                StartRetrying();
                return false;
            }
            window.Closed += OnWindowClosed;
            _windows[item.Key] = (window, item);
        }
        _retries = 0;
        UpdatePauses();
        return true;
    }

    private void CloseAll()
    {
        foreach (var (window, _) in _windows.Values)
        {
            window.Closed -= OnWindowClosed;
            window.Close();
        }
        _windows.Clear();
    }

    // If Explorer restarts, it takes our windows down with it. Put them back.
    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (!_running) return;
        CloseAll();
        StartRetrying();
    }

    private void StartRetrying()
    {
        SetStatus("Waiting for the desktop to be ready…");
        _retryTimer.Start();
    }

    private void Retry()
    {
        if (!_running || _unloaded) { _retryTimer.Stop(); return; }
        if (Rebuild()) return;
        if (++_retries >= 40) // about 2 minutes
        {
            _retryTimer.Stop();
            SetStatus("Could not find the desktop behind your icons. Try restarting Windows Explorer, then press Set as wallpaper.");
        }
    }

    // ---------------- Resting ----------------

    private void OnConditionsChanged()
    {
        if (!_running || _watcher is null) return;

        // Locked or screen off: nobody can see it.
        bool hidden = _watcher.IsLocked || _watcher.IsScreenOff;
        if (_settings.UnloadWhenLockedOrScreenOff)
        {
            if (hidden && !_unloaded)
            {
                // Close the players completely, so they use no memory at all.
                if (_settings.SetStaticWallpaperWhenStopped) LeaveStillPicture();
                _unloaded = true;
                _retryTimer.Stop();
                CloseAll();
                SetStatus(_watcher.IsLocked ? "Resting while the PC is locked" : "Resting while the screen is off");
                return;
            }
            if (!hidden && _unloaded)
            {
                _unloaded = false;
                Rebuild();
                return;
            }
            if (_unloaded) return;
        }

        // On battery we may want a different copy of the file. If so, start over with it.
        if (_retryTimer.IsEnabled) return;
        if (PlanChanged()) { Rebuild(); return; }
        UpdatePauses();
    }

    private void UpdatePauses()
    {
        if (!_running) return;
        if (_unloaded) return;

        string? reason = WhyEverythingRests();
        var covered = _watcher?.FindCoveredScreens(_settings.PauseOnFullscreen, _settings.PauseOnMaximized) ?? [];
        int allScreens = Monitors.All().Count;
        int resting = 0;

        foreach (var (window, item) in _windows.Values)
        {
            // A wallpaper across all screens rests only when every screen is covered.
            bool isCovered = item.Monitor == IntPtr.Zero ? covered.Count >= allScreens : covered.Contains(item.Monitor);
            bool rest = reason is not null || isCovered;
            window.SetPaused(rest);
            if (rest) resting++;
        }

        if (_windows.Count == 0) return;
        // A wallpaper that can't play (a broken file, a format Windows can't play...) must not be called "Playing".
        var broken = _windows.Values.FirstOrDefault(w => w.Window.Problem is not null);
        if (reason is not null) SetStatus(reason);
        else if (broken.Window is not null)
            SetStatus($"Can't play \"{Path.GetFileName(broken.Item.FilePath)}\": {broken.Window.Problem}");
        else if (resting == _windows.Count) SetStatus("Resting: a window is covering the desktop");
        else if (resting > 0) SetStatus("Playing (resting on covered screens)");
        else SetStatus(DesktopLayer.Problem ?? "Playing");
    }

    /// <summary>Returns why every wallpaper should rest, or null if they can play.</summary>
    private string? WhyEverythingRests()
    {
        if (_manualPause) return "Paused";
        if (_settings.RespectReduceMotion && !SystemParameters.ClientAreaAnimation)
            return "Resting: animation effects are off in Windows settings";
        var power = PowerState.Read();
        if (_settings.PauseOnEnergySaver && power.SaverOn) return "Resting: energy saver is on";
        if (_settings.PauseOnBattery && power.OnBattery) return "Resting: on battery";
        if (_settings.PauseBelowBatteryPercent > 0 && power.OnBattery && power.Percent < _settings.PauseBelowBatteryPercent)
            return $"Resting: battery is below {_settings.PauseBelowBatteryPercent}%";
        if (!_settings.UnloadWhenLockedOrScreenOff && _watcher is { } w && (w.IsLocked || w.IsScreenOff))
            return "Resting: nobody can see the screen";
        return null;
    }

    private void LeaveStillPicture()
    {
        var pieces = new List<(BitmapSource, RECT)>();
        foreach (var (window, item) in _windows.Values)
            if (window.CaptureFrame() is { } frame) pieces.Add((frame, item.Area));
        // Apply remembers your own Windows wallpaper first (once), so it can be put back later. Save that right away.
        if (StaticWallpaper.Apply(pieces, _settings.Fit, _settings))
        {
            try { SettingsStore.Save(_settings); }
            catch (Exception ex) { Log.Error("Saving settings after leaving a still picture", ex); }
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        StateChanged?.Invoke();
    }
}
