using System.Windows.Interop;

namespace DriftWall;

/// <summary>
/// An invisible window. Windows sends it window messages (WM_*), like "the screen turned off"
/// (WM_POWERBROADCAST), "the computer was locked" (WM_WTSSESSION_CHANGE) or "someone clicked the
/// tray icon". Other parts of DriftWall listen in.
/// </summary>
internal sealed class MessageWindow : IDisposable
{
    public delegate void MessageHandler(int message, IntPtr wParam, IntPtr lParam, ref bool handled);

    private readonly HwndSource _source;
    public IntPtr Handle => _source.Handle;
    public event MessageHandler? Message;

    public MessageWindow()
    {
        // A normal (top-level) window that is never shown. It must not be a "message-only" window (HWND_MESSAGE),
        // because those don't get broadcast messages like "TaskbarCreated" (the taskbar came back).
        _source = new HwndSource(new HwndSourceParameters("DriftWall messages")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP: a window with no border
        });
        _source.AddHook(Hook);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        Message?.Invoke(msg, wParam, lParam, ref handled);
        return IntPtr.Zero;
    }

    public void Dispose() => _source.Dispose();
}
