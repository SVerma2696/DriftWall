using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DriftWall;

public partial class App : Application
{
    private const string InstanceName = "DriftWall.SingleInstance";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private MessageWindow? _messages;
    private PauseWatcher? _watcher;
    private TrayIcon? _tray;
    private MenuItem? _pauseItem;
    private MainWindow? _main;
    private bool _trayHintShown;

    public bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // "--selftest file": open the main window, check nothing breaks, write the answer to the file, and quit.
        // Handy for automatic build checks.
        int selfTest = Array.FindIndex(e.Args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        if (selfTest >= 0)
        {
            RunSelfTest(e.Args.ElementAtOrDefault(selfTest + 1) ?? Path.Combine(Path.GetTempPath(), "driftwall-selftest.txt"));
            return;
        }

        // Only one DriftWall at a time. If one is already running, wave at it so it shows its window, and leave.
        _instanceMutex = new Mutex(true, InstanceName + ".Mutex", out bool isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        if (!isFirst)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }
        var listener = new Thread(() =>
        {
            while (_showSignal.WaitOne())
            {
                if (IsExiting) return;
                Dispatcher.BeginInvoke(ShowMainWindow);
            }
        }) { IsBackground = true, Name = "DriftWall show listener" };
        listener.Start();

        // Keep running even when no window is open (the wallpaper still plays).
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Write problems into driftwall.log in DriftWall's folder, including any crash, so they can be found later.
        Log.Folder = SettingsStore.DataFolder;
        DispatcherUnhandledException += (_, args) => Log.Error("Crash", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) Log.Error("Crash (helper thread)", ex);
        };

        var settings = SettingsStore.Load();
        _messages = new MessageWindow();
        _watcher = new PauseWatcher(_messages);
        WallpaperService.Current.Initialize(settings, _watcher);

        _main = new MainWindow(settings);
        MainWindow = _main;
        CreateTray();
        WallpaperService.Current.StateChanged += UpdateTray;
        UpdateTray();

        // Started by Windows at sign-in: stay quietly in the tray.
        bool startHidden = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        _main.StartSavedWallpaper(userAction: !startHidden);
        if (!startHidden) _main.Show();
    }

    private void CreateTray()
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeItem("Open DriftWall", ShowMainWindow));
        _pauseItem = MakeItem("Pause", () => WallpaperService.Current.TogglePause());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(MakeItem("Stop wallpaper", () => _main?.StopWallpaper()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Exit", ExitApp));

        _tray = new TrayIcon(_messages!, menu);
        _tray.Clicked += ShowMainWindow;
    }

    private static MenuItem MakeItem(string text, Action action)
    {
        var item = new MenuItem { Header = text };
        item.Click += (_, _) => action();
        return item;
    }

    private void UpdateTray()
    {
        var service = WallpaperService.Current;
        if (_pauseItem is not null)
        {
            _pauseItem.IsEnabled = service.IsRunning;
            _pauseItem.Header = service.IsPaused ? "Resume" : "Pause";
        }
        _tray?.SetTooltip("DriftWall: " + service.Status);
    }

    public void ShowMainWindow()
    {
        if (_main is null) return;
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    /// <summary>The first time you close the window, tell the user DriftWall is still in the tray.</summary>
    public void NotifyStillRunning()
    {
        if (_trayHintShown) return;
        _trayHintShown = true;
        _tray?.ShowMessage("DriftWall is still running", "Your wallpaper keeps playing. Click the tray icon to open DriftWall, or right-click it to exit.");
    }

    public void ExitApp()
    {
        IsExiting = true;
        Shutdown();
    }

    private void RunSelfTest(string resultFile)
    {
        try
        {
            SettingsStore.ReadOnly = true; // never change your real settings during a test
            var settings = SettingsStore.Load();
            var window = new MainWindow(settings);
            window.Show();
            window.UpdateLayout();
            window.RunSelfTestChecks();
            IsExiting = true;
            window.Close();
            File.WriteAllText(resultFile, "ok");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            File.WriteAllText(resultFile, "failed\n" + ex);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        WallpaperService.Current.Shutdown();
        _main?.SaveSettings();
        _tray?.Dispose();
        _watcher?.Dispose();
        _messages?.Dispose();
        _showSignal?.Set(); // wake the listener thread so it can finish
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
