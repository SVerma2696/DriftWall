using System.Runtime.InteropServices;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>
/// Slides our window in between the normal desktop picture and your desktop icons,
/// so the video plays behind the icons.
///
/// Windows has two ways of building the desktop:
///  - Old way (Windows 10, and Windows 11 before 24H2): a window called "WorkerW" sits behind the icons. We go inside it.
///  - New way (Windows 11 24H2 and newer): the icons and WorkerW both live inside "Progman". We go between them.
/// </summary>
internal static class DesktopLayer
{
    // 0x052C is a window message Microsoft doesn't document. Sent to Progman, it asks Explorer to make
    // the WorkerW window that sits behind the icons. Wallpaper apps (Lively, Wallpaper Engine...) all use it.
    private const uint SpawnWorkerMessage = 0x052C;

    /// <summary>Puts the window behind the icons and over the area <paramref name="area"/> (real pixels).</summary>
    /// <returns>False if we could not find the right spot. Then we do nothing, so your icons stay visible.</returns>
    public static bool Attach(IntPtr window, RECT area)
    {
        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return false;

        // Ask Explorer to make WorkerW. We ask two ways because different Windows versions listen to different ones.
        SendMessageTimeout(progman, SpawnWorkerMessage, IntPtr.Zero, IntPtr.Zero, SMTO_NORMAL, 1000, out _);
        SendMessageTimeout(progman, SpawnWorkerMessage, new IntPtr(0xD), new IntPtr(0x1), SMTO_NORMAL, 1000, out _);

        MakeChild(window);

        // New way: icons live inside Progman.
        var icons = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        var workerInside = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        if (icons != IntPtr.Zero)
        {
            // Progman draws in a special way here (it has WS_EX_NOREDIRECTIONBITMAP).
            // Our window must be "layered" (WS_EX_LAYERED) or it will not show up.
            SetStyle(window, GWL_EXSTYLE, GetStyle(window, GWL_EXSTYLE) | WS_EX_LAYERED);
            SetLayeredWindowAttributes(window, 0, 255, LWA_ALPHA);

            if (SetParent(window, progman) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0) return false;
            // Stack order, top to bottom: icons, our video, the plain desktop picture.
            Place(window, progman, area, icons, 0);
            if (workerInside != IntPtr.Zero)
                SetWindowPos(workerInside, window, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            return true;
        }

        // Old way: the WorkerW right after the window that holds the icons is behind them.
        var worker = FindOldWorker();
        if (worker == IntPtr.Zero) return false; // We never use Progman itself here: that would cover the icons.
        if (SetParent(window, worker) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0) return false;
        Place(window, worker, area, IntPtr.Zero, SWP_NOZORDER);
        return true;
    }

    /// <summary>Moves the window to cover <paramref name="area"/> again, for example after screens change.</summary>
    public static void Reposition(IntPtr window, RECT area)
    {
        var parent = GetParent(window);
        if (parent != IntPtr.Zero) Place(window, parent, area, IntPtr.Zero, SWP_NOZORDER);
    }

    private static void Place(IntPtr window, IntPtr parent, RECT area, IntPtr insertAfter, uint extraFlags)
    {
        // DriftWall counts in real pixels (it is "per-monitor DPI aware", see app.manifest), and that is what SetWindowPos wants.
        // A window inside another window is placed from the parent's top-left corner, so we convert.
        var corner = new POINT { X = area.Left, Y = area.Top };
        ScreenToClient(parent, ref corner);
        SetWindowPos(window, insertAfter, corner.X, corner.Y, area.Width, area.Height,
            SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED | extraFlags);
    }

    /// <summary>Turns a normal window into a "child" window with no border or title bar.</summary>
    private static void MakeChild(IntPtr window)
    {
        var style = GetStyle(window, GWL_STYLE);
        SetStyle(window, GWL_STYLE, (style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME)) | WS_CHILD);
        SetStyle(window, GWL_EXSTYLE, GetStyle(window, GWL_EXSTYLE) & ~WS_EX_APPWINDOW);
    }

    private static IntPtr FindOldWorker()
    {
        IntPtr worker = IntPtr.Zero;
        EnumWindows((top, _) =>
        {
            if (FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                worker = FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return worker;
    }
}
