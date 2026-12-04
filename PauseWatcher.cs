using System.Runtime.InteropServices;
using System.Windows.Threading;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>What the battery is doing right now.</summary>
public readonly record struct PowerState(bool OnBattery, int Percent, bool SaverOn)
{
    public static PowerState Read()
    {
        if (!GetSystemPowerStatus(out var s)) return new(false, 100, false);
        return new(
            OnBattery: s.ACLineStatus == 0,
            Percent: s.BatteryLifePercent > 100 ? 100 : s.BatteryLifePercent,
            SaverOn: s.SystemStatusFlag == 1);
    }
}

/// <summary>
/// Keeps an eye on things that should make the wallpaper rest:
/// windows that are maximized or full-screen, the battery, energy saver,
/// the lock screen, the screen turning off, and the "animation effects" switch in Windows.
///
/// Instead of checking every few seconds, Windows tells us the moment something changes.
/// (We still check every 30 seconds too, just in case we missed something.)
/// </summary>
internal sealed class PauseWatcher : IDisposable
{
    // Window message IDs (WM_*) Windows sends to our hidden window, and the values that come with them.
    // Look these names up in Microsoft's docs to learn more.
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int WM_WTSSESSION_CHANGE = 0x02B1;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;

    // Power setting GUIDs we ask Windows to tell us about (with RegisterPowerSettingNotification).
    private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");        // screen on / off / dim
    private static readonly Guid GUID_POWER_SAVING_STATUS = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");          // battery saver on / off
    private static readonly Guid GUID_ACDC_POWER_SOURCE = new("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");            // plugged in / unplugged
    private static readonly Guid GUID_BATTERY_PERCENTAGE_REMAINING = new("A7AD8041-B45A-4CAE-87A3-EECBB468A9E1"); // battery % changed

    // WinEvent IDs (EVENT_*) we ask for with SetWinEventHook: things other windows do.
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint EVENT_OBJECT_CLOAKED = 0x8017;
    private const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
    private const uint WINEVENT_OUTOFCONTEXT = 0;
    private const int OBJID_WINDOW = 0;

    private static readonly string[] DesktopClasses =
        ["Progman", "WorkerW", "SHELLDLL_DefView", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "DriftWall messages"];

    private readonly MessageWindow _window;
    private readonly List<IntPtr> _powerNotifications = [];
    private readonly List<IntPtr> _hooks = [];
    private readonly WinEventProc _hookCallback; // kept here so it is not thrown away while Windows still uses it
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _settleDisplay = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly DispatcherTimer _safetyCheck = new() { Interval = TimeSpan.FromSeconds(30) };

    public bool IsLocked { get; private set; }
    public bool IsScreenOff { get; private set; }

    /// <summary>Something changed that might matter. (Waits a moment so a burst of messages only counts once.)</summary>
    public event Action? Changed;
    /// <summary>Screens were added, removed, or changed size.</summary>
    public event Action? ScreensChanged;

    public PauseWatcher(MessageWindow window)
    {
        _window = window;
        _window.Message += OnMessage;

        // Ask Windows to send WM_POWERBROADCAST when any of these power settings change.
        foreach (var setting in new[] { GUID_CONSOLE_DISPLAY_STATE, GUID_POWER_SAVING_STATUS, GUID_ACDC_POWER_SOURCE, GUID_BATTERY_PERCENTAGE_REMAINING })
        {
            var id = setting;
            var handle = RegisterPowerSettingNotification(window.Handle, ref id, 0); // 0 = DEVICE_NOTIFY_WINDOW_HANDLE
            if (handle != IntPtr.Zero) _powerNotifications.Add(handle);
        }
        // Ask for WM_WTSSESSION_CHANGE when the PC is locked or unlocked (0 = NOTIFY_FOR_THIS_SESSION).
        WTSRegisterSessionNotification(window.Handle, 0);

        _hookCallback = OnWinEvent;
        Hook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND);
        Hook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND);
        Hook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND);
        Hook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE);
        Hook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE);
        Hook(EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED);

        _settle.Tick += (_, _) => { _settle.Stop(); Changed?.Invoke(); };
        _settleDisplay.Tick += (_, _) => { _settleDisplay.Stop(); ScreensChanged?.Invoke(); };
        _safetyCheck.Tick += (_, _) => Changed?.Invoke();
        _safetyCheck.Start();
    }

    private void Hook(uint first, uint last)
    {
        var hook = SetWinEventHook(first, last, IntPtr.Zero, _hookCallback, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (hook != IntPtr.Zero) _hooks.Add(hook);
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Only care about whole windows (OBJID_WINDOW), not the mouse pointer, buttons inside windows, and so on.
        if (idObject != OBJID_WINDOW || idChild != 0) return;
        Poke();
    }

    private void OnMessage(int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case WM_POWERBROADCAST when wParam == PBT_POWERSETTINGCHANGE:
                var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                if (setting.PowerSetting == GUID_CONSOLE_DISPLAY_STATE) IsScreenOff = setting.Data == 0; // 0 = off, 1 = on, 2 = dimmed
                Poke();
                break;
            case WM_POWERBROADCAST when wParam == PBT_APMRESUMEAUTOMATIC: // the computer woke up from sleep
                IsScreenOff = false;
                Poke();
                break;
            case WM_WTSSESSION_CHANGE:
                if (wParam == WTS_SESSION_LOCK) IsLocked = true;
                else if (wParam == WTS_SESSION_UNLOCK) IsLocked = false;
                Poke();
                break;
            case WM_SETTINGCHANGE: // for example, "animation effects" was switched
                Poke();
                break;
            case WM_DISPLAYCHANGE:
                _settleDisplay.Stop();
                _settleDisplay.Start();
                break;
        }
    }

    /// <summary>Wait a moment, then tell everyone. Lots of pokes close together become one.</summary>
    private void Poke()
    {
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>
    /// Finds every screen that is hidden behind a maximized or full-screen window.
    /// No one can see the wallpaper there, so it can rest.
    /// </summary>
    public HashSet<IntPtr> FindCoveredScreens(bool fullScreen, bool maximized)
    {
        var covered = new HashSet<IntPtr>();
        if (!fullScreen && !maximized) return covered;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd)) return true;
            if (DesktopClasses.Contains(ClassOf(hwnd))) return true; // the desktop and taskbar don't count

            // Skip see-through helper windows (like game overlays and pop-up tips).
            var ex = GetStyle(hwnd, GWL_EXSTYLE);
            if ((ex & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0) return true;

            var screen = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONULL);
            if (screen == IntPtr.Zero || covered.Contains(screen)) return true;

            if (maximized && IsZoomed(hwnd))
            {
                covered.Add(screen);
                return true;
            }
            if (fullScreen && GetWindowRect(hwnd, out var rect))
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(screen, ref info) &&
                    rect.Left <= info.rcMonitor.Left && rect.Top <= info.rcMonitor.Top &&
                    rect.Right >= info.rcMonitor.Right && rect.Bottom >= info.rcMonitor.Bottom)
                    covered.Add(screen);
            }
            return true;
        }, IntPtr.Zero);
        return covered;
    }

    public void Dispose()
    {
        _settle.Stop();
        _settleDisplay.Stop();
        _safetyCheck.Stop();
        foreach (var hook in _hooks) UnhookWinEvent(hook);
        foreach (var handle in _powerNotifications) UnregisterPowerSettingNotification(handle);
        WTSUnRegisterSessionNotification(_window.Handle);
        _window.Message -= OnMessage;
    }

    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
}
