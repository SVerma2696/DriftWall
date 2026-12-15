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
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private RemovalRecord? _undo;          // the last removal, while its Undo button is showing
    private int _dismissedMissingCount = -1; // "Dismiss" hides the missing bar until this number changes
    private DateTime _lastMissingCheck;    // when we last looked for wallpapers missing too long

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
        // News got lost: look through the folder again. Files already in the library are skipped.
        _folderWatcher.FolderNeedsRescan += folder => AddPaths(FolderWatcher.ScanNow([folder]), select: false);
        _folderWatcher.Watch(_settings.WatchFolders);
        AddPaths(FolderWatcher.ScanNow(_settings.WatchFolders), select: false);

        FillInSettings();
        RefreshScreens();
        RefreshStatuses();
        RemoveMissingTooLong(); // only does something if that setting is on (it is off at first)
        ShowDetails();
        UpdateToolsAvailability();
        UpdateEngineStatus();
        UpdateSunInfo();
        AboutText.Text = $"DriftWall {typeof(App).Assembly.GetName().Version?.ToString(3)} · free and open source (MIT license)" +
                         (SettingsStore.IsPortable ? " · portable mode" : "");
        DataFolderText.Text = "DriftWall keeps its settings, the copies it makes, and a small error log (driftwall.log) here: " + SettingsStore.DataFolder;

        // If the settings file was damaged and DriftWall had to use the backup, say so once, when the window first shows.
        if (SettingsStore.LastLoadNote is { } note && !SettingsStore.ReadOnly) // (never pop up during the self-test)
            Loaded += (_, _) => MessageBox.Show(this, note, "DriftWall");

        SourceInitialized += (_, _) => NativeMethods.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
        Closing += MainWindow_Closing;
        WallpaperService.Current.StateChanged += OnServiceChanged;
        _clock.Tick += (_, _) => OnClockTick();
        _clock.Start();
        _noticeTimer.Tick += (_, _) => HideNotice();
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
        int found = 0;
        foreach (var path in paths.Where(MediaFiles.IsMedia))
        {
            if (_settings.Find(path) is not null) continue;

            // Same name and same size as a wallpaper whose file went missing? Then it's that file, moved.
            // Point the old wallpaper at it instead of adding a second copy of it.
            if (LibraryLogic.FindMovedMatch(_settings, path) is { } moved && _items.FirstOrDefault(i => i.Entry == moved) is { } movedItem)
            {
                Relink(movedItem, path, keepCopies: true);
                found++;
                continue;
            }

            var entry = new LibraryEntry
            {
                Path = path,
                Credit = copyCreditFrom?.Credit,
                License = copyCreditFrom?.License,
                SourceUrl = copyCreditFrom?.SourceUrl,
                FileSize = SizeInBytes(path),                 // remembered so we can spot this file again if it ever moves
                Fingerprint = LibraryLogic.Fingerprint(path), // and this makes sure it's really the same file
            };
            _settings.Library.Add(entry);
            var item = AddItem(entry); // add every file to the list, not just the first one
            first ??= item;
        }
        if (first is null && found == 0) return;
        SaveSettings();
        RefreshStatuses();
        if (found > 0)
        {
            WallpaperService.Current.SettingsChanged(); // a found file may be one that should be playing
            ShowNotice(found == 1 ? "Found 1 moved wallpaper." : $"Found {found} moved wallpapers.");
        }
        if (first is not null && (select || WallpaperList.SelectedItem is null))
        {
            WallpaperList.SelectedItems.Clear();
            WallpaperList.SelectedItem = first;
        }
    }

    /// <summary>
    /// The one place that takes wallpapers off the list. It NEVER deletes, moves or renames your files:
    /// it only changes DriftWall's list (settings.json). Afterwards you get an Undo button for about 10 seconds.
    /// </summary>
    /// <param name="askAboutCopies">True to offer to delete the copies DriftWall made for these wallpapers.</param>
    /// <param name="message">What the little message says. Leave it empty for "Removed 3 wallpapers."</param>
    private void RemoveItem(IReadOnlyCollection<WallpaperItem> items, bool askAboutCopies = true, string? message = null)
    {
        if (items.Count == 0) return;
        var record = LibraryLogic.Remove(_settings, items.Select(i => i.Entry));
        foreach (var item in items) _items.Remove(item);
        SaveSettings();

        if (record.WasInUse)
        {
            // One of them was on screen. Show what's left, or stop if nothing is.
            bool anythingLeft = _settings.Mode == ScreenMode.Span ? _settings.ActivePath is not null : _settings.ScreenPaths.Count > 0;
            if (anythingLeft) WallpaperService.Current.Play(); else WallpaperService.Current.Stop();
        }
        RefreshStatuses();

        // Done after the wallpaper changed, so a copy that was playing is no longer in use.
        if (askAboutCopies) OfferToDeleteCopies(record.Entries);

        _undo = record;
        ShowNotice(message ?? (record.Count == 1 ? $"Removed \"{items.First().Name}\"." : $"Removed {record.Count} wallpapers."), canUndo: true);
    }

    /// <summary>Asks once if DriftWall should also delete the copies it made (optimized copies and loops) for these wallpapers.</summary>
    private void OfferToDeleteCopies(IReadOnlyList<LibraryEntry> removed)
    {
        var copies = LibraryLogic.CopiesOf(_settings, removed, MediaTools.OutputFolder);
        if (copies.Count == 0) return;
        string these = removed.Count == 1 ? "this wallpaper" : "these wallpapers";
        string files = copies.Count == 1 ? "1 file" : $"{copies.Count} files";
        if (MessageBox.Show(this,
                $"Also delete the copies DriftWall made for {these}? ({files}, {Megabytes(LibraryLogic.SizeOf(copies))})\n\n" +
                "Your original files are not touched.",
                "DriftWall", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        var result = LibraryLogic.DeleteCopies(_settings, copies, MediaTools.OutputFolder);
        if (result.Failed.Count > 0)
            MessageBox.Show(this, $"{result.Failed.Count} of the copies couldn't be deleted right now (maybe they are still in use).\n" +
                                  "You can try again later with \"Clean up unused copies\" on the App tab.", "DriftWall");
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_undo is not { } record) return;
        _undo = null;
        var restored = LibraryLogic.Undo(_settings, record);
        foreach (var entry in restored)
        {
            // The list on screen is kept in the same order as the library, so this puts it back in its old spot.
            var item = new WallpaperItem(entry);
            _items.Insert(Math.Min(_settings.Library.IndexOf(entry), _items.Count), item);
            _ = LoadThumbnailAsync(item);
        }
        SaveSettings();
        FillInSettings(); // so the day and night choices show up again
        if (record.WasInUse) WallpaperService.Current.Play();
        RefreshStatuses();
        ShowNotice(restored.Count == 1 ? "Put 1 wallpaper back." : $"Put {restored.Count} wallpapers back.");
    }

    /// <summary>Points a wallpaper at its file's new spot, and redraws its row.</summary>
    private void Relink(WallpaperItem item, string newPath, bool keepCopies)
    {
        LibraryLogic.Relink(_settings, item.Entry, newPath, keepCopies);
        item.IsMissing = false;
        item.Refresh();
        _ = LoadThumbnailAsync(item); // it may be a different picture now
    }

    /// <summary>Updates the little labels: "All screens", "Screen 2", "Missing"...</summary>
    private void RefreshStatuses()
    {
        // Remember file sizes and when files went missing (used to find moved files, and by the auto-cleanup).
        if (LibraryLogic.UpdateMissingInfo(_settings, DateTime.Now)) SaveSettings();

        var screens = Monitors.All();
        foreach (var item in _items)
        {
            item.IsMissing = LibraryLogic.IsMissing(item.Entry);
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
        LocateButton.Visibility = Selected is { IsMissing: true } && SelectedItems.Count == 1 ? Visibility.Visible : Visibility.Collapsed;

        // The bar above the list: "3 wallpapers can't be found."
        int missing = _items.Count(i => i.IsMissing);
        MissingText.Text = missing == 1 ? "1 wallpaper can't be found." : $"{missing} wallpapers can't be found.";
        MissingBar.Visibility = missing > 0 && missing != _dismissedMissingCount ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DismissMissing_Click(object sender, RoutedEventArgs e)
    {
        _dismissedMissingCount = _items.Count(i => i.IsMissing); // comes back if more go missing (or some are found)
        MissingBar.Visibility = Visibility.Collapsed;
    }

    private void RemoveMissing_Click(object sender, RoutedEventArgs e)
    {
        var missing = _items.Where(i => i.IsMissing).ToList();
        if (missing.Count == 0) return;
        var names = string.Join("\n", missing.Take(15).Select(i => "•  " + i.Name)) +
                    (missing.Count > 15 ? $"\n…and {missing.Count - 15} more" : "");
        string these = missing.Count == 1 ? "this wallpaper" : $"these {missing.Count} wallpapers";
        if (MessageBox.Show(this, $"Remove {these} from your library?\n\n{names}\n\nThe files themselves are not touched.",
                "DriftWall", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        RemoveItem(missing);
    }

    private async void LookForMissing_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Where might the missing files be now?" };
        if (dialog.ShowDialog(this) != true) return;
        var folder = dialog.FolderName;

        // Only file names we are looking for are worth checking.
        var wanted = _items.Where(i => i.IsMissing).Select(i => Path.GetFileName(i.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int missingBefore = _items.Count(i => i.IsMissing);
        ShowNotice("Looking for missing files…");
        List<string> candidates;
        try
        {
            // Looking through a big folder can take a while, so do it in the background.
            candidates = await Task.Run(() => Directory
                .EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => wanted.Contains(Path.GetFileName(f)))
                .ToList());
        }
        catch (Exception ex)
        {
            ShowNotice("Couldn't look in that folder: " + ex.Message);
            return;
        }

        // The same check as when adding files: same name, same size AND same content (fingerprint).
        AddPaths(candidates.Where(f => LibraryLogic.FindMovedMatch(_settings, f) is not null).ToList(), select: false);
        int stillMissing = _items.Count(i => i.IsMissing);
        int unknownSize = _items.Count(i => i.IsMissing && (i.Entry.FileSize is null || i.Entry.Fingerprint is null));
        int foundNow = missingBefore - stillMissing;
        if (foundNow <= 0)
        {
            string text = "No moved files found there. DriftWall looks for the same file name, the same size and the same content.";
            if (unknownSize > 0)
                text += $"\n\n{unknownSize} of the missing wallpapers were added before DriftWall started remembering what their files look like, " +
                        "so it can't be sure which file is theirs. Pick one and use \"Locate file…\" instead.";
            HideNotice();
            MessageBox.Show(this, text, "DriftWall");
        }
    }

    private void LocateFile_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        var dialog = new OpenFileDialog
        {
            Title = $"Where is \"{item.Name}\" now?",
            Filter = MediaFiles.DialogFilter,
            FileName = Path.GetFileName(item.Path),
        };
        if (Path.GetDirectoryName(item.Path) is { } oldFolder && Directory.Exists(oldFolder)) dialog.InitialDirectory = oldFolder;
        if (dialog.ShowDialog(this) != true) return;

        var chosen = dialog.FileName;
        if (string.Equals(chosen, item.Path, StringComparison.OrdinalIgnoreCase)) { RefreshStatuses(); return; }
        if (_settings.Find(chosen) is not null)
        {
            MessageBox.Show(this, "That file is already in your library as another wallpaper.", "DriftWall");
            return;
        }
        // If it is surely the same file, keep the optimized copies. If it might be a different one, they don't fit any more.
        Relink(item, chosen, keepCopies: LibraryLogic.IsSameFile(item.Entry, chosen));
        SaveSettings();
        RefreshStatuses();
        ShowDetails();
        WallpaperService.Current.SettingsChanged(); // if it should be playing, it can now
        ShowNotice($"\"{item.Name}\" found again.");
    }

    /// <summary>Removes wallpapers missing for longer than the App tab says. Off unless you turn it on.</summary>
    private void RemoveMissingTooLong()
    {
        _lastMissingCheck = DateTime.Now;
        int days = _settings.RemoveMissingAfterDays;
        var tooOld = LibraryLogic.MissingTooLong(_settings, DateTime.Now, days);
        var items = _items.Where(i => tooOld.Contains(i.Entry)).ToList();
        // Goes through the normal remove, so the Undo button shows up. The files are not touched (they're gone anyway).
        if (items.Count > 0)
            RemoveItem(items, askAboutCopies: false,
                message: $"Removed {items.Count} wallpaper{(items.Count == 1 ? "" : "s")} missing for over {days} days.");
    }

    // ---- The little message next to the status, like "Removed 3 wallpapers. [Undo]" ----

    private void ShowNotice(string text, bool canUndo = false)
    {
        NoticeText.Text = text;
        UndoButton.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        if (!canUndo) _undo = null; // a new message means the old removal can't be undone any more
        NoticeBar.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start(); // goes away by itself after about 10 seconds
    }

    private void HideNotice()
    {
        _noticeTimer.Stop();
        NoticeBar.Visibility = Visibility.Collapsed;
        _undo = null;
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

    /// <summary>The wallpaper shown in the details panel (the first one picked).</summary>
    private WallpaperItem? Selected => WallpaperList.SelectedItem as WallpaperItem;
    /// <summary>Every wallpaper picked in the list (Ctrl-click and Shift-click pick more than one).</summary>
    private List<WallpaperItem> SelectedItems => WallpaperList.SelectedItems.Cast<WallpaperItem>().ToList();

    private void ShowDetails()
    {
        var item = Selected;
        DetailsPanel.IsEnabled = item is not null;
        SelectedName.Text = item?.Name ?? "Pick a wallpaper";
        SelectedPath.Text = item?.Path ?? "";
        LocateButton.Visibility = item is { IsMissing: true } && SelectedItems.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (item is null)
        {
            SelectedInfo.Text = "";
            CreditBox.Text = LicenseBox.Text = SourceBox.Text = "";
            return;
        }
        var notes = new List<string>();
        int picked = SelectedItems.Count;
        if (picked > 1) notes.Add($"{picked} wallpapers picked. \"Remove from library\" works on all of them. The other buttons use \"{item.Name}\".");
        if (item.IsMissing) notes.Add("This file can't be found. It stays in your library until you remove it. Moved it? Use \"Locate file…\".");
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
        catch (Exception ex)
        {
            Log.Error("Opening pack " + dialog.FileName, ex);
            MessageBox.Show(this, "Could not open this pack:\n" + ex.Message, "DriftWall");
        }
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
        if (e.Key == Key.Delete && SelectedItems is { Count: > 0 } picked) RemoveItem(picked);
        else if (e.Key == Key.Enter && Selected is { } chosen && ScreenCombo.SelectedItem is ScreenTarget target) SetWallpaper(chosen, target);
    }

    // "Remove from library" (button and right-click menu): takes every picked wallpaper off the list. Files stay where they are.
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItems is { Count: > 0 } picked) RemoveItem(picked);
    }

    // Right-click menu: only show what makes sense for what is picked.
    private void WallpaperList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var picked = SelectedItems;
        if (picked.Count == 0) { e.Handled = true; return; } // right-clicked empty space: no menu
        bool one = picked.Count == 1;
        MenuSet.IsEnabled = one && !picked[0].IsMissing;
        MenuShow.IsEnabled = one;
        MenuLocate.Visibility = one && picked[0].IsMissing ? Visibility.Visible : Visibility.Collapsed;
        MenuRemove.Header = one ? "Remove from library" : $"Remove {picked.Count} from library";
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

    // Opens File Explorer with the file picked. If the file is gone, opens the folder it used to be in.
    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        if (File.Exists(item.Path))
            Process.Start("explorer.exe", $"/select,\"{item.Path}\"");
        else if (Path.GetDirectoryName(item.Path) is { } folder && Directory.Exists(folder))
            Process.Start("explorer.exe", $"\"{folder}\"");
        else
            MessageBox.Show(this, "Neither the file nor its folder can be found. If it was on a USB drive, plug it in.", "DriftWall");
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
            var (label, details) = await CostMeter.MeasureAsync(TimeSpan.FromSeconds(10),
                () => WallpaperService.Current.Status.StartsWith("Playing", StringComparison.Ordinal), cancel);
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
        catch (OperationCanceledException) { ToolStatus.Text = "Cancelled. Nothing was changed."; }
        catch (Exception ex)
        {
            Log.Error(what, ex);
            ToolStatus.Text = "That didn't work: " + ex.Message;
        }
        finally
        {
            _toolCancel.Dispose();
            _toolCancel = null;
            ToolProgress.IsIndeterminate = false;
            ToolProgress.Visibility = CancelToolButton.Visibility = Visibility.Collapsed;
        }
    }

    private static string SizeOf(string file) => File.Exists(file) ? Megabytes(new FileInfo(file).Length) : "?";
    private static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024):0.#} MB";
    private static long? SizeInBytes(string file)
    {
        try { return new FileInfo(file).Length; }
        catch { return null; }
    }

    // ================= Settings tabs =================

    /// <summary>Copies the settings into the boxes and checkboxes on screen.</summary>
    private void FillInSettings()
    {
        _fillingIn = true;
        try
        {
            Pick(FitCombo, _settings.Fit.ToString());
            Pick(EngineCombo, _settings.Engine.ToString());
            Pick(GifMemoryCombo, _settings.GifMemoryLimitMb.ToString(CultureInfo.InvariantCulture));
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
            AutoRemoveMissingCheck.IsChecked = _settings.RemoveMissingAfterDays > 0;
            AutoRemoveDaysBox.Text = (_settings.RemoveMissingAfterDays > 0 ? _settings.RemoveMissingAfterDays : 30).ToString();
        }
        finally { _fillingIn = false; }
    }

    /// <summary>Copies what is in the boxes and checkboxes back into the settings.</summary>
    private void ReadSettings()
    {
        _settings.Fit = Enum.TryParse<FitMode>(TagOf(FitCombo), out var fit) ? fit : FitMode.Fill;
        _settings.Engine = Enum.TryParse<VideoEngine>(TagOf(EngineCombo), out var engine) ? engine : VideoEngine.Automatic;
        _settings.SmoothLoops = SmoothLoopsCheck.IsChecked == true;
        _settings.GifMemoryLimitMb = int.TryParse(TagOf(GifMemoryCombo), out var gifMb) ? gifMb : 512;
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
        _settings.RemoveMissingAfterDays = AutoRemoveMissingCheck.IsChecked == true ? Math.Clamp(Number(AutoRemoveDaysBox.Text, 30), 1, 3650) : 0;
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

    private void RestoreWallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.OriginalWallpaper is null)
        {
            RestoreText.Text = "Nothing to put back: DriftWall hasn't changed your Windows wallpaper.";
            return;
        }
        if (StaticWallpaper.RestoreOriginal(_settings))
        {
            SaveSettings();
            RestoreText.Text = "Done. Your old Windows wallpaper is back (you see it when DriftWall stops).";
        }
        else RestoreText.Text = "That didn't work. You can pick a wallpaper in Windows Settings → Personalization → Background.";
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsStore.DataFolder);
        Process.Start("explorer.exe", $"\"{SettingsStore.DataFolder}\"");
    }

    // Deletes files in DriftWall's "made" folder that no wallpaper on the list uses. Never anything outside that folder.
    private void CleanUpCopies_Click(object sender, RoutedEventArgs e)
    {
        var unused = LibraryLogic.UnusedCopies(_settings, MediaTools.OutputFolder);
        if (unused.Count == 0)
        {
            CleanUpText.Text = "Nothing to clean up: every copy DriftWall made is still used.";
            return;
        }
        string files = unused.Count == 1 ? "1 file" : $"{unused.Count} files";
        if (MessageBox.Show(this,
                $"Delete {files} that DriftWall made and no wallpaper uses any more? This frees {Megabytes(LibraryLogic.SizeOf(unused))}.\n\n" +
                "They are only copies in DriftWall's \"made\" folder. Your original files are not touched, " +
                "and you can make the copies again with \"Optimize for my PC\".",
                "DriftWall", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        var result = LibraryLogic.DeleteCopies(_settings, unused, MediaTools.OutputFolder);
        CleanUpText.Text = $"Deleted {result.Deleted} file{(result.Deleted == 1 ? "" : "s")} and freed {Megabytes(result.BytesFreed)}." +
                           (result.Failed.Count > 0 ? $" {result.Failed.Count} couldn't be deleted (maybe in use)." : "");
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
        if (DateTime.Now - _lastMissingCheck >= TimeSpan.FromDays(1)) RemoveMissingTooLong(); // once a day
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
        Changed(nameof(IsMissing)); // the row looks different when the file is missing
        Changed(nameof(Name));      // the file may have a new name after "Locate file…"
        Changed(nameof(Path));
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
