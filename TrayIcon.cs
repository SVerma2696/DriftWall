using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>
/// The little DriftWall picture next to the clock.
/// Left-click opens DriftWall. Right-click shows a menu.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    private const int CallbackMessage = 0x8000 + 1; // our own message number (WM_APP + 1)
    private const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205;
    private const uint IMAGE_ICON = 1;

    private readonly MessageWindow _window;
    private readonly uint _taskbarCreated;
    private readonly IntPtr _icon;
    private bool _added;

    public ContextMenu Menu { get; }
    public event Action? Clicked;

    public TrayIcon(MessageWindow window, ContextMenu menu)
    {
        _window = window;
        Menu = menu;
        // Windows sends this when the taskbar restarts. Then we must add our icon again.
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _icon = LoadAppIcon();
        _window.Message += OnMessage;
        Add();
    }

    /// <summary>Loads DriftWall's own icon from the .exe (or the plain Windows one if that fails).</summary>
    private static IntPtr LoadAppIcon()
    {
        // .NET stores the app icon inside the .exe as icon resource ID 32512 (the same number as IDI_APPLICATION).
        int size = GetSystemMetrics(49); // the small-icon size for this screen
        var icon = LoadImage(GetModuleHandle(null), new IntPtr(32512), IMAGE_ICON, size, size, 0);
        return icon != IntPtr.Zero ? icon : LoadIcon(IntPtr.Zero, new IntPtr(32512));
    }

    private NOTIFYICONDATA NewData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = "DriftWall",
        szInfo = "",
        szInfoTitle = "",
    };

    private void Add()
    {
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
    }

    /// <summary>Changes the words you see when you hover over the icon.</summary>
    public void SetTooltip(string text)
    {
        if (!_added) return;
        var data = NewData(NIF_TIP);
        data.szTip = text.Length > 127 ? text[..127] : text;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>Shows a little message bubble from the icon.</summary>
    public void ShowMessage(string title, string text)
    {
        if (!_added) return;
        var data = NewData(NIF_INFO);
        data.szInfoTitle = title;
        data.szInfo = text;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void OnMessage(int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == _taskbarCreated) { Add(); return; }
        if (message != CallbackMessage) return;
        handled = true;
        switch ((int)lParam)
        {
            case WM_LBUTTONUP:
                Clicked?.Invoke();
                break;
            case WM_RBUTTONUP:
                // Bring our hidden window forward first, so the menu closes when you click somewhere else.
                SetForegroundWindow(_window.Handle);
                Menu.Placement = PlacementMode.MousePoint;
                Menu.IsOpen = true;
                break;
        }
    }

    public void Dispose()
    {
        _window.Message -= OnMessage;
        if (_added)
        {
            var data = NewData(0);
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
    }
}
