using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DriftWall;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ObservableCollection<WallpaperItem> _items = [];
    private readonly FolderWatcher _folderWatcher;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private DateTime _lastShuffle = DateTime.Now;
    private bool? _wasDay;
    private bool _fillingIn; // true while we copy settings into the boxes, so the boxes don't "change" settings back
    private CancellationTokenSource? _toolCancel;

    public MainWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        WallpaperList.ItemsSource = _items;
        DayCombo.ItemsSource = _items;
        NightCombo.ItemsSource = _items;

        foreach (var entry in _settings.Library) AddItem(entry);

        _folderWatcher = new FolderWatcher(Dispatcher);
        _folderWatcher.FileAppeared += path => AddPaths([path], select: false);
        _folderWatcher.Watch(_settings.WatchFolders);
        AddPaths(FolderWatcher.ScanNow(_settings.WatchFolders), select: false);

        FillInSettings();
        RefreshScreens();
        RefreshStatuses();
        ShowDetails();
        UpdateToolsAvailability();
        UpdateEngineStatus();
        UpdateSunInfo();
        AboutText.Text = $"DriftWall {typeof(App).Assembly.GetName().Version?.ToString(3)} · free and open source (MIT license)" +
                         (SettingsStore.IsPortable ? " · portable mode" : "");
        DataFolderText.Text = "DriftWall keeps its settings and the copies it makes here: " + SettingsStore.DataFolder;

        SourceInitialized += (_, _) => NativeMethods.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
        Closing += MainWindow_Closing;
        WallpaperService.Current.StateChanged += OnServiceChanged;
        _clock.Tick += (_, _) => OnClockTick();
        _clock.Start();
        OnServiceChanged();
    }

    // ================= Starting and stopping =================

    /// <summary>Starts whatever wallpaper was playing last time.</summary>
    public void StartSavedWallpaper(bool userAction)
    {
        bool hasWallpaper = _settings.Mode == ScreenMode.Span ? _settings.ActivePath is not null : _settings.ScreenPaths.Count > 0;
        if (!hasWallpaper) return;
        // If the desktop isn't ready yet (right after signing in), DriftWall quietly keeps trying. No pop-ups.
        WallpaperService.Current.Play();
        RefreshStatuses();
    }

    public void StopWallpaper()
    {
        WallpaperService.Current.Stop();
        _settings.ActivePath = null;
        _settings.ScreenPaths.Clear();
        SaveSettings();
        RefreshStatuses();
    }

    private void SetWallpaper(WallpaperItem item, ScreenTarget target)
    {
        if (item.IsMissing)
        {
            MessageBox.Show(this, "This file can't be found right now. If it is on a USB drive or in OneDrive, make sure it is available.", "DriftWall");
            return;
        }

        switch (target.Kind)
        {
            case TargetKind.Span:
                _settings.Mode = ScreenMode.Span;
                _settings.ActivePath = item.Path;
                break;
            case TargetKind.EveryScreen:
                _settings.Mode = ScreenMode.PerScreen;
                foreach (var screen in Monitors.All()) _settings.ScreenPaths[screen.DeviceName] = item.Path;
                break;
            case TargetKind.OneScreen:
                if (_settings.Mode == ScreenMode.Span)
                {
                    // Switching from "one across all screens" to "one per screen":
                    // the other screens keep showing what they showed before.
                    _settings.ScreenPaths.Clear();
                    if (_settings.ActivePath is { } current)
                        foreach (var screen in Monitors.All()) _settings.ScreenPaths[screen.DeviceName] = current;
                    _settings.Mode = ScreenMode.PerScreen;
                }
                _settings.ScreenPaths[target.DeviceName!] = item.Path;
                break;
        }
        SaveSettings();
        if (!WallpaperService.Current.Play())
            MessageBox.Show(this, "The desktop isn't ready yet. DriftWall will keep trying for a couple of minutes.\n\n" +
                                  "If nothing happens, restart Windows Explorer (or sign out and back in), then try again.", "DriftWall");
        RefreshStatuses();
    }

    /// <summary>Puts one wallpaper on every screen (used by shuffle and day/night).</summary>
    private void ShowEverywhere(string path)
    {
        if (_settings.Mode == ScreenMode.Span) _settings.ActivePath = path;
        else foreach (var screen in Monitors.All()) _settings.ScreenPaths[screen.DeviceName] = path;
        SaveSettings();
        WallpaperService.Current.Play();
        RefreshStatuses();
    }

    // ================= Library =================

    private WallpaperItem AddItem(LibraryEntry entry)
    {
        var item = new WallpaperItem(entry);
        _items.Add(item);
        _ = LoadThumbnailAsync(item);
        return item;
    }

    private async Task LoadThumbnailAsync(WallpaperItem item)
    {
        var source = File.Exists(item.Entry.OptimizedPath) ? item.Entry.OptimizedPath! : item.Path;
        item.Thumbnail = await Thumbnails.GetAsync(source, 256);
    }

    private void AddPaths(IEnumerable<string> paths, bool select, LibraryEntry? copyCreditFrom = null)
    {
        WallpaperItem? first = null;
        foreach (var path in paths.Where(MediaFiles.IsMedia))
        {
            if (_settings.Find(path) is not null) continue;
            var entry = new LibraryEntry
            {
                Path = path,
                Credit = copyCreditFrom?.Credit,
                License = copyCreditFrom?.License,
                SourceUrl = copyCreditFrom?.SourceUrl,
            };
            _settings.Library.Add(entry);
            var item = AddItem(entry); // add every file to the list, not just the first one
            first ??= item;
        }
        if (first is null) return;
        SaveSettings();
        RefreshStatuses();
        if (select || WallpaperList.SelectedItem is null) WallpaperList.SelectedItem = first;
    }

    private void RemoveItem(WallpaperItem item)
    {
        bool wasPlaying = item.Path.Equals(_settings.ActivePath, StringComparison.OrdinalIgnoreCase) ||
                          _settings.ScreenPaths.Values.Contains(item.Path, StringComparer.OrdinalIgnoreCase);
        if (item.Path.Equals(_settings.ActivePath, StringComparison.OrdinalIgnoreCase)) _settings.ActivePath = null;
        foreach (var key in _settings.ScreenPaths.Where(p => p.Value.Equals(item.Path, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList())
            _settings.ScreenPaths.Remove(key);
        if (item.Path.Equals(_settings.DayPath, StringComparison.OrdinalIgnoreCase)) _settings.DayPath = null;
        if (item.Path.Equals(_settings.NightPath, StringComparison.OrdinalIgnoreCase)) _settings.NightPath = null;
        _settings.Library.Remove(item.Entry);
        _items.Remove(item);
        SaveSettings();

        if (wasPlaying)
        {
            bool anythingLeft = _settings.Mode == ScreenMode.Span ? _settings.ActivePath is not null : _settings.ScreenPaths.Count > 0;
            if (anythingLeft) WallpaperService.Current.Play(); else WallpaperService.Current.Stop();
        }
        RefreshStatuses();
    }

    /// <summary>Updates the little labels: "All screens", "Screen 2", "Missing"...</summary>
    private void RefreshStatuses()
    {
        var screens = Monitors.All();
        foreach (var item in _items)
        {
            item.IsMissing = !File.Exists(item.Path) && !File.Exists(item.Entry.OptimizedPath);
            string status = "";
            if (_settings.Mode == ScreenMode.Span && item.Path.Equals(_settings.ActivePath, StringComparison.OrdinalIgnoreCase))
                status = screens.Count > 1 ? "All screens" : "Active";
            else if (_settings.Mode == ScreenMode.PerScreen)
            {
                var on = screens.Where(s => _settings.ScreenPaths.TryGetValue(s.DeviceName, out var p) &&
                                            p.Equals(item.Path, StringComparison.OrdinalIgnoreCase)).ToList();
                if (on.Count > 0) status = on.Count == screens.Count && screens.Count > 1 ? "Every screen"
                                         : screens.Count == 1 ? "Active"
                                         : string.Join(", ", on.Select(s => $"Screen {s.Number}"));
            }
            if (item.IsMissing) status = "Missing";
            item.Status = status;
            item.Refresh();
        }
        EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshScreens()
    {
        var targets = new List<ScreenTarget> { new(TargetKind.Span, null, "All screens (one wallpaper stretched across)") };
        var screens = Monitors.All();
        if (screens.Count > 1)
        {
            targets.Add(new(TargetKind.EveryScreen, null, "Every screen (a copy on each)"));
            targets.AddRange(screens.Select(s => new ScreenTarget(TargetKind.OneScreen, s.DeviceName, s.Label)));
        }
        var previous = ScreenCombo.SelectedItem as ScreenTarget;
        ScreenCombo.ItemsSource = targets;
        ScreenCombo.SelectedItem = targets.FirstOrDefault(t => t == previous) ?? targets[0];
    }

    private WallpaperItem? Selected => WallpaperList.SelectedItem as WallpaperItem;

    private void ShowDetails()
    {
        var item = Selected;
        DetailsPanel.IsEnabled = item is not null;
        SelectedName.Text = item?.Name ?? "Pick a wallpaper";
        SelectedPath.Text = item?.Path ?? "";
        if (item is null)
        {
            SelectedInfo.Text = "";
            CreditBox.Text = LicenseBox.Text = SourceBox.Text = "";
            return;
        }
        var notes = new List<string>();
        if (item.IsMissing) notes.Add("This file can't be found. It stays in your library until you remove it.");
        if (File.Exists(item.Entry.OptimizedPath)) notes.Add("Plays the optimized copy made for your screen.");
        if (File.Exists(item.Entry.LitePath)) notes.Add("Has a light copy for battery time.");
        if (item.Entry.Cost is not null) notes.Add($"Weight: {item.Entry.Cost}. {item.Entry.CostDetails}");
        if (Path.GetExtension(item.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase) && !File.Exists(item.Entry.OptimizedPath))
            notes.Add("Tip: GIFs keep every frame in memory. \"Optimize for my PC\" turns it into a much lighter MP4.");
        SelectedInfo.Text = string.Join("\n", notes);
        CreditBox.Text = item.Entry.Credit ?? "";
        LicenseBox.Text = item.Entry.License ?? "";
        SourceBox.Text = item.Entry.SourceUrl ?? "";
    }

    // ================= Buttons in the library =================

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose moving wallpapers", Filter = MediaFiles.DialogFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == true) AddPaths(dialog.FileNames, select: true);
    }

    private void AddWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Pick a folder to watch for new wallpapers" };
        if (dialog.ShowDialog(this) != true) return;
        if (!_settings.WatchFolders.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase))
            _settings.WatchFolders.Add(dialog.FolderName);
        _folderWatcher.Watch(_settings.WatchFolders);
        WatchFolderList.ItemsSource = _settings.WatchFolders.ToList();
        AddPaths(FolderWatcher.ScanNow([dialog.FolderName]), select: true);
        SaveSettings();
    }

    private void RemoveWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        if (WatchFolderList.SelectedItem is not string folder) return;
        _settings.WatchFolders.Remove(folder);
        _folderWatcher.Watch(_settings.WatchFolders);
        WatchFolderList.ItemsSource = _settings.WatchFolders.ToList();
        SaveSettings();
    }

    private void ImportPack_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Open a DriftWall pack", Filter = Packs.DialogFilter };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var (entry, _) = Packs.Import(dialog.FileName);
            AddPaths([entry.Path], select: true, copyCreditFrom: entry);
        }
        catch (Exception ex) { MessageBox.Show(this, "Could not open this pack:\n" + ex.Message, "DriftWall"); }
    }

    private void SetWallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } item && ScreenCombo.SelectedItem is ScreenTarget target) SetWallpaper(item, target);
        else MessageBox.Show(this, "Add and pick a wallpaper first.", "DriftWall");
    }

    private void WallpaperList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only when the double-click is on a wallpaper (not on the empty space).
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(WallpaperList, source) is ListBoxItem &&
            Selected is { } item && ScreenCombo.SelectedItem is ScreenTarget target)
            SetWallpaper(item, target);
    }

    private void WallpaperList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && Selected is { } item) RemoveItem(item);
        else if (e.Key == Key.Enter && Selected is { } chosen && ScreenCombo.SelectedItem is ScreenTarget target) SetWallpaper(chosen, target);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } item) RemoveItem(item);
    }

    private void WallpaperList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetails();

    private void Details_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        static string? Clean(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        item.Entry.Credit = Clean(CreditBox.Text);
        item.Entry.License = Clean(LicenseBox.Text);
        item.Entry.SourceUrl = Clean(SourceBox.Text);
        SaveSettings();
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } item && File.Exists(item.Path))
            Process.Start("explorer.exe", $"/select,\"{item.Path}\"");
    }

    // ---- Drag and drop ----

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped) return;
        // You can drop files, or whole folders (we take the GIFs and videos inside).
        var files = dropped.SelectMany(p => Directory.Exists(p) ? FolderWatcher.ScanNow([p]) : [p]);
        AddPaths(files, select: true);
    }

    // ================= Tools =================

    private void UpdateToolsAvailability()
    {
        bool hasFfmpeg = MediaTools.FfmpegPath is not null;
        OptimizeButton.IsEnabled = CrossfadeButton.IsEnabled = PingPongButton.IsEnabled = hasFfmpeg;
        FfmpegHint.Visibility = hasFfmpeg ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Optimize_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item || !File.Exists(item.Path)) return;
        // Make it big enough for the biggest screen.
        var screens = Monitors.All();
        int width = screens.Max(s => s.Bounds.Width), height = screens.Max(s => s.Bounds.Height);
        await RunTool("Optimizing", async (progress, cancel) =>
        {
            var (full, lite) = await MediaTools.OptimizeAsync(item.Path, width, height, progress, cancel);
            item.Entry.OptimizedPath = full;
            item.Entry.LitePath = lite;
            SaveSettings();
            await LoadThumbnailAsync(item);
            WallpaperService.Current.SettingsChanged(); // if it's playing, switch to the new copy
            ShowDetails();
            return $"Done. DriftWall now plays the optimized copy ({SizeOf(full)}), and a light copy ({SizeOf(lite)}) on battery.";
        });
    }

    private async void LoopCrossfade_Click(object sender, RoutedEventArgs e) => await MakeLoop(LoopStyle.Crossfade);
    private async void LoopPingPong_Click(object sender, RoutedEventArgs e) => await MakeLoop(LoopStyle.PingPong);

    private async Task MakeLoop(LoopStyle style)
    {
        if (Selected is not { } item || !File.Exists(item.Path)) return;
        await RunTool("Making a smooth loop", async (progress, cancel) =>
        {
            var output = await MediaTools.MakeLoopAsync(item.Path, style, progress, cancel);
            AddPaths([output], select: true, copyCreditFrom: item.Entry);
            return $"Done. The new loop was added to your library ({SizeOf(output)}).";
        });
    }

    private async void Measure_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        bool playing = WallpaperService.Current.PlayingFiles.Any(f =>
            f.Equals(item.Path, StringComparison.OrdinalIgnoreCase) ||
            f.Equals(item.Entry.OptimizedPath, StringComparison.OrdinalIgnoreCase) ||
            f.Equals(item.Entry.LitePath, StringComparison.OrdinalIgnoreCase));
        if (!playing)
        {
            if (ScreenCombo.SelectedItem is not ScreenTarget target) return;
            SetWallpaper(item, target); // it has to play to be measured
        }
        if (!WallpaperService.Current.Status.StartsWith("Playing", StringComparison.Ordinal))
        {
            MessageBox.Show(this, $"The wallpaper isn't playing right now ({WallpaperService.Current.Status}).\nMeasure it while it plays.", "DriftWall");
            return;
        }
        await RunTool("Measuring", async (progress, cancel) =>
        {
            ToolProgress.IsIndeterminate = true;
            await Task.Delay(TimeSpan.FromSeconds(3), cancel); // let it settle in first
            var (label, details) = await CostMeter.MeasureAsync(TimeSpan.FromSeconds(10));
            ToolProgress.IsIndeterminate = false;
            item.Entry.Cost = label;
            item.Entry.CostDetails = details;
            SaveSettings();
            item.Refresh();
            ShowDetails();
            return $"{label}. {details}";
        });
    }

    private void ExportPack_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        if (string.IsNullOrWhiteSpace(item.Entry.License) &&
            MessageBox.Show(this, "This wallpaper has no license written down. Only share clips you made, or clips whose license lets you share them.\n\nExport anyway?",
                "DriftWall", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        var dialog = new SaveFileDialog { Title = "Save the pack", Filter = Packs.DialogFilter, FileName = item.Name + "-driftwall-pack.zip" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Packs.Export(item.Entry, dialog.FileName, _settings.Fit);
            ToolStatus.Text = "Pack saved: " + dialog.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, "Could not save the pack:\n" + ex.Message, "DriftWall"); }
    }

    private void CancelTool_Click(object sender, RoutedEventArgs e) => _toolCancel?.Cancel();

    /// <summary>Runs a slow job with a progress bar and a Cancel button. Only one job at a time.</summary>
    private async Task RunTool(string what, Func<IProgress<double>, CancellationToken, Task<string>> job)
    {
        if (_toolCancel is not null) { ToolStatus.Text = "Please wait for the current job to finish."; return; }
        _toolCancel = new CancellationTokenSource();
        ToolProgress.Value = 0;
        ToolProgress.Visibility = CancelToolButton.Visibility = Visibility.Visible;
        ToolStatus.Text = what + "… this can take a while.";
        var progress = new Progress<double>(p =>
        {
            ToolProgress.Value = p;
            ToolStatus.Text = $"{what}… {p:P0}";
        });
        try { ToolStatus.Text = await job(progress, _toolCancel.Token); }
        catch (OperationCanceledException) { ToolStatus.Text = "Cancelled."; }
        catch (Exception ex) { ToolStatus.Text = "That didn't work: " + ex.Message; }
        finally
        {
            _toolCancel.Dispose();
            _toolCancel = null;
            ToolProgress.IsIndeterminate = false;
            ToolProgress.Visibility = CancelToolButton.Visibility = Visibility.Collapsed;
        }
    }

    private static string SizeOf(string file) => File.Exists(file) ? $"{new FileInfo(file).Length / (1024.0 * 1024):0.#} MB" : "?";

    // ================= Settings tabs =================

    /// <summary>Copies the settings into the boxes and checkboxes on screen.</summary>
    private void FillInSettings()
    {
        _fillingIn = true;
        try
        {
            Pick(FitCombo, _settings.Fit.ToString());
            Pick(EngineCombo, _settings.Engine.ToString());
            SmoothLoopsCheck.IsChecked = _settings.SmoothLoops;
            ShuffleCheck.IsChecked = _settings.ShuffleMinutes > 0;
            ShuffleMinutesBox.Text = (_settings.ShuffleMinutes > 0 ? _settings.ShuffleMinutes : 30).ToString();
            DayNightCheck.IsChecked = _settings.DayNightEnabled;
            DayCombo.SelectedItem = _items.FirstOrDefault(i => i.Path.Equals(_settings.DayPath, StringComparison.OrdinalIgnoreCase));
            NightCombo.SelectedItem = _items.FirstOrDefault(i => i.Path.Equals(_settings.NightPath, StringComparison.OrdinalIgnoreCase));
            LatitudeBox.Text = _settings.Latitude?.ToString(CultureInfo.InvariantCulture) ?? "";
            LongitudeBox.Text = _settings.Longitude?.ToString(CultureInfo.InvariantCulture) ?? "";
            DayStartsBox.Text = _settings.DayStarts;
            NightStartsBox.Text = _settings.NightStarts;

            PauseMaximizedCheck.IsChecked = _settings.PauseOnMaximized;
            PauseFullscreenCheck.IsChecked = _settings.PauseOnFullscreen;
            UnloadLockedCheck.IsChecked = _settings.UnloadWhenLockedOrScreenOff;
            PauseOnBatteryCheck.IsChecked = _settings.PauseOnBattery;
            PauseBelowCheck.IsChecked = _settings.PauseBelowBatteryPercent > 0;
            PauseBelowBox.Text = (_settings.PauseBelowBatteryPercent > 0 ? _settings.PauseBelowBatteryPercent : 30).ToString();
            EnergySaverCheck.IsChecked = _settings.PauseOnEnergySaver;
            LiteOnBatteryCheck.IsChecked = _settings.UseLiteCopyOnBattery;
            ReduceMotionCheck.IsChecked = _settings.RespectReduceMotion;
            StaticWallpaperCheck.IsChecked = _settings.SetStaticWallpaperWhenStopped;

            StartWithWindowsCheck.IsChecked = StartupRegistration.IsEnabled;
            WatchFolderList.ItemsSource = _settings.WatchFolders.ToList();
        }
        finally { _fillingIn = false; }
    }

    /// <summary>Copies what is in the boxes and checkboxes back into the settings.</summary>
    private void ReadSettings()
    {
        _settings.Fit = Enum.TryParse<FitMode>(TagOf(FitCombo), out var fit) ? fit : FitMode.Fill;
        _settings.Engine = Enum.TryParse<VideoEngine>(TagOf(EngineCombo), out var engine) ? engine : VideoEngine.Automatic;
        _settings.SmoothLoops = SmoothLoopsCheck.IsChecked == true;
        _settings.ShuffleMinutes = ShuffleCheck.IsChecked == true ? Math.Clamp(Number(ShuffleMinutesBox.Text, 30), 1, 1440) : 0;
        _settings.DayNightEnabled = DayNightCheck.IsChecked == true;
        _settings.DayPath = (DayCombo.SelectedItem as WallpaperItem)?.Path;
        _settings.NightPath = (NightCombo.SelectedItem as WallpaperItem)?.Path;
        _settings.Latitude = Coordinate(LatitudeBox.Text, 90);
        _settings.Longitude = Coordinate(LongitudeBox.Text, 180);
        _settings.DayStarts = TimeSpan.TryParse(DayStartsBox.Text, out var d) ? d.ToString(@"hh\:mm") : "07:00";
        _settings.NightStarts = TimeSpan.TryParse(NightStartsBox.Text, out var n) ? n.ToString(@"hh\:mm") : "19:00";

        _settings.PauseOnMaximized = PauseMaximizedCheck.IsChecked == true;
        _settings.PauseOnFullscreen = PauseFullscreenCheck.IsChecked == true;
        _settings.UnloadWhenLockedOrScreenOff = UnloadLockedCheck.IsChecked == true;
        _settings.PauseOnBattery = PauseOnBatteryCheck.IsChecked == true;
        _settings.PauseBelowBatteryPercent = PauseBelowCheck.IsChecked == true ? Math.Clamp(Number(PauseBelowBox.Text, 30), 1, 99) : 0;
        _settings.PauseOnEnergySaver = EnergySaverCheck.IsChecked == true;
        _settings.UseLiteCopyOnBattery = LiteOnBatteryCheck.IsChecked == true;
        _settings.RespectReduceMotion = ReduceMotionCheck.IsChecked == true;
        _settings.SetStaticWallpaperWhenStopped = StaticWallpaperCheck.IsChecked == true;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_fillingIn || !IsLoaded) return;
        bool dayNightBefore = _settings.DayNightEnabled;
        ReadSettings();
        SaveSettings();
        FillInSettings(); // shows cleaned-up values, like "30" when you typed "abc"
        WallpaperService.Current.SettingsChanged();
        UpdateSunInfo();
        if (_settings.DayNightEnabled && (!dayNightBefore || sender == DayCombo || sender == NightCombo ||
                                          sender == LatitudeBox || sender == LongitudeBox))
        {
            _wasDay = null; // check day or night right away
            OnClockTick();
        }
    }

    private void PlayerSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_fillingIn || !IsLoaded) return;
        ReadSettings();
        SaveSettings();
        UpdateEngineStatus();
        WallpaperService.Current.SettingsChanged(restartPlayers: true);
    }

    private void UpdateEngineStatus()
    {
        EngineStatus.Text = MpvPlayer.IsAvailable
            ? "mpv found: " + MpvPlayer.LibraryPath + ". It loops perfectly and plays more formats."
            : "mpv not found. To use it, download libmpv-2.dll (see the README) and put it next to DriftWall.exe.";
    }

    private void UpdateSunInfo()
    {
        if (_settings.Latitude is double lat && _settings.Longitude is double lon)
        {
            var (rise, set) = SunTimes.For(DateTime.Now, lat, lon);
            SunInfo.Text = rise is { } r && set is { } s
                ? $"Today: sunrise {r:t}, sunset {s:t}."
                : "Today the sun doesn't rise or set where you are.";
        }
        else SunInfo.Text = $"Using fixed times: day from {_settings.DayStarts}, night from {_settings.NightStarts}.";
    }

    private void StartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        try { StartupRegistration.Set(StartWithWindowsCheck.IsChecked == true); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not change the startup setting:\n{ex.Message}", "DriftWall");
            StartWithWindowsCheck.IsChecked = StartupRegistration.IsEnabled;
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsStore.DataFolder);
        Process.Start("explorer.exe", $"\"{SettingsStore.DataFolder}\"");
    }

    private static void Pick(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items[0];
    private static string TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static int Number(string text, int fallback) => int.TryParse(text.Trim(), out var n) ? n : fallback;
    private static double? Coordinate(string text, double limit) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v) <= limit
            ? v : null;

    // ================= Clock: shuffle, day and night, missing files =================

    private void OnClockTick()
    {
        RefreshStatuses();
        if (!WallpaperService.Current.IsRunning) return;

        if (_settings.DayNightEnabled && (_settings.DayPath ?? _settings.NightPath) is not null)
        {
            bool isDay = SunTimes.IsDay(_settings, DateTime.Now);
            if (_wasDay != isDay && (isDay ? _settings.DayPath : _settings.NightPath) is { } want && File.Exists(want))
                ShowEverywhere(want);
            _wasDay = isDay;
            return; // day/night wins over shuffle
        }

        if (_settings.ShuffleMinutes > 0 && DateTime.Now - _lastShuffle >= TimeSpan.FromMinutes(_settings.ShuffleMinutes))
        {
            _lastShuffle = DateTime.Now;
            var playing = WallpaperService.Current.PlayingFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var choices = _items.Where(i => !i.IsMissing && !playing.Contains(i.Path)).ToList();
            if (choices.Count > 0) ShowEverywhere(choices[Random.Shared.Next(choices.Count)].Path);
        }
    }

    // ================= Bottom bar =================

    private void OnServiceChanged()
    {
        var service = WallpaperService.Current;
        StatusText.Text = service.Status;
        PauseButton.Content = service.IsPaused ? "Resume" : "Pause";
        PauseButton.IsEnabled = service.IsRunning;
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => WallpaperService.Current.TogglePause();
    private void Stop_Click(object sender, RoutedEventArgs e) => StopWallpaper();
    private void Exit_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ExitApp();

    // Closing the window only hides it. The wallpaper keeps playing, and the tray icon brings the window back.
    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (Application.Current is App app && !app.IsExiting)
        {
            e.Cancel = true;
            Hide();
            app.NotifyStillRunning();
        }
    }

    public void SaveSettings()
    {
        try { SettingsStore.Save(_settings); }
        catch (Exception ex) { StatusText.Text = "Could not save settings: " + ex.Message; }
    }

    /// <summary>Used by "--selftest": opens every tab once, to be sure all of them load.</summary>
    internal void RunSelfTestChecks()
    {
        for (int i = 0; i < Tabs.Items.Count; i++)
        {
            Tabs.SelectedIndex = i;
            UpdateLayout();
        }
        Tabs.SelectedIndex = 0;
    }
}

public enum TargetKind { Span, EveryScreen, OneScreen }

/// <summary>A choice in the "Show on" list.</summary>
public sealed record ScreenTarget(TargetKind Kind, string? DeviceName, string Label);

/// <summary>One row in the library list.</summary>
public sealed class WallpaperItem : INotifyPropertyChanged
{
    private static readonly Brush ActiveBrush = (Brush)Application.Current.FindResource("AccentBrush");
    private static readonly Brush MissingBrush = (Brush)Application.Current.FindResource("WarningBrush");
    private BitmapSource? _thumbnail;

    public WallpaperItem(LibraryEntry entry) => Entry = entry;

    public LibraryEntry Entry { get; }
    public string Path => Entry.Path;
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public string FormatLine =>
        System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant() +
        (File.Exists(Entry.OptimizedPath) ? "  ·  optimized" : "") +
        (Entry.Credit is { } credit ? "  ·  by " + credit : "") +
        "  ·  " + Path;
    public string Status { get; set; } = "";
    public Brush StatusBrush => IsMissing ? MissingBrush : ActiveBrush;
    public string Cost => Entry.Cost ?? "";
    public bool IsMissing { get; set; }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; Changed(); }
    }

    /// <summary>Tells the screen to redraw this row.</summary>
    public void Refresh()
    {
        Changed(nameof(Status));
        Changed(nameof(StatusBrush));
        Changed(nameof(Cost));
        Changed(nameof(FormatLine));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Adds DriftWall to the list of apps Windows starts when you sign in (only for you, not other users).</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DriftWall";

    private static string Command => $"\"{Environment.ProcessPath}\" --minimized";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value &&
                   string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled) key.SetValue(ValueName, Command);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
