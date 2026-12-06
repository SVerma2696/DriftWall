using System.Runtime.InteropServices;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>
/// Slides our window in between the normal desktop picture and your desktop icons,
/// so the video plays behind the icons.
///
/// Windows has two ways of building the desktop:
///  - Old way (Windows 10, and Windows 11 before 24H2): a window called "WorkerW" sits behind the icons. We go inside it.
///  - New way (Windows 11 24H2 and newer): the icons and WorkerW both live inside "Progman". We go between them,
///    inside a little "holder" window (see below).
/// </summary>
internal static class DesktopLayer
{
    // 0x052C is a window message Microsoft doesn't document. Sent to Progman, it asks Explorer to make
    // the WorkerW window that sits behind the icons. Wallpaper apps (Lively, Wallpaper Engine...) all use it.
    private const uint SpawnWorkerMessage = 0x052C;

    // The holder: a plain, empty Windows window that only holds our WPF window.
    //
    // Why we need it: on the new desktop, Progman draws in a special way (it has WS_EX_NOREDIRECTIONBITMAP).
    // A window inside it only shows up if it is "layered" (WS_EX_LAYERED). But WPF windows refuse that style:
    // WPF quietly removes it again, unless the window is see-through (AllowsTransparency), which is far too
    // slow for video. A plain Windows window keeps the style fine (app.manifest must say Windows 8 or newer).
    // So: Progman → holder (layered) → our WPF window. Windows inside a layered window show up too.
    private const string HolderClass = "DriftWallHolder";
    private static readonly WndProc HolderProc = DefWindowProc; // kept here so it is never thrown away while in use
    private static bool _holderClassReady;

    /// <summary>
    /// If a window we placed may not be visible, this says why. Otherwise null.
    /// WallpaperService clears it before it places a new set of windows, and shows it instead of "Playing".
    /// </summary>
    public static string? Problem { get; set; }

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
        if (icons != IntPtr.Zero)
        {
            var holder = MakeHolder(progman, area);
            if (holder == IntPtr.Zero) return false;
            if (SetParent(window, holder) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            {
                DestroyWindow(holder);
                return false;
            }
            PlaceInHolder(window, holder, area);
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
        if (parent == IntPtr.Zero) return;
        if (ClassOf(parent) == HolderClass) PlaceInHolder(window, parent, area);
        else Place(window, parent, area, IntPtr.Zero, SWP_NOZORDER);
    }

    /// <summary>The holder this window sits in, or zero if it has none (old desktop).</summary>
    public static IntPtr HolderOf(IntPtr window)
    {
        var parent = GetParent(window);
        return parent != IntPtr.Zero && ClassOf(parent) == HolderClass ? parent : IntPtr.Zero;
    }

    /// <summary>Throws away a holder once its window has closed.</summary>
    public static void RemoveHolder(IntPtr holder)
    {
        if (holder != IntPtr.Zero && IsWindow(holder) && ClassOf(holder) == HolderClass) DestroyWindow(holder);
    }

    /// <summary>Makes a new, empty, layered holder window inside Progman.</summary>
    private static IntPtr MakeHolder(IntPtr progman, RECT area)
    {
        var instance = GetModuleHandle(null);
        if (!_holderClassReady)
        {
            var windowClass = new WNDCLASS
            {
                lpfnWndProc = HolderProc,
                hInstance = instance,
                hbrBackground = GetStockObject(BLACK_BRUSH), // black until the video starts
                lpszClassName = HolderClass,
            };
            _holderClassReady = RegisterClass(ref windowClass) != 0 || Marshal.GetLastWin32Error() == 1410; // 1410 = "already made"
            if (!_holderClassReady) return IntPtr.Zero;
        }

        var corner = new POINT { X = area.Left, Y = area.Top };
        ScreenToClient(progman, ref corner);
        var holder = CreateWindowEx((int)WS_EX_LAYERED, HolderClass, "DriftWall wallpaper holder",
            unchecked((int)(WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN)),
            corner.X, corner.Y, area.Width, area.Height, progman, IntPtr.Zero, instance, IntPtr.Zero);
        if (holder != IntPtr.Zero) MakeLayered(holder);
        return holder;
    }

    /// <summary>Puts the holder in the right spot and stack order, and makes our window fill it.</summary>
    private static void PlaceInHolder(IntPtr window, IntPtr holder, RECT area)
    {
        var progman = GetParent(holder);
        MakeLayered(holder); // in case Explorer took it away
        // Stack order, top to bottom: icons, our holder(s), Windows' own wallpaper (WorkerW).
        Place(holder, progman, area, FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null), 0);
        // Inside the holder, our window starts at its top-left corner and is just as big.
        SetWindowPos(window, IntPtr.Zero, 0, 0, area.Width, area.Height,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED);
        SendWallpaperToBack(progman);
        CheckVisible(holder, progman);
    }

    private static void MakeLayered(IntPtr window)
    {
        var ex = GetStyle(window, GWL_EXSTYLE);
        if ((ex & WS_EX_LAYERED) == 0) SetStyle(window, GWL_EXSTYLE, ex | WS_EX_LAYERED);
        SetLayeredWindowAttributes(window, 0, 255, LWA_ALPHA); // fully solid
    }

    /// <summary>
    /// Puts Windows' own wallpaper layer (the WorkerW inside Progman) at the very bottom (HWND_BOTTOM).
    /// We used to put it right under the newest window. With one window per screen, that buried
    /// every window we had already added for the other screens underneath Windows' wallpaper.
    /// </summary>
    private static void SendWallpaperToBack(IntPtr progman)
    {
        for (var worker = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null); worker != IntPtr.Zero;
             worker = FindWindowEx(progman, worker, "WorkerW", null))
            SetWindowPos(worker, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>Checks the holder really is layered and above Windows' wallpaper. If not, says so.</summary>
    private static void CheckVisible(IntPtr holder, IntPtr progman)
    {
        if ((GetStyle(holder, GWL_EXSTYLE) & WS_EX_LAYERED) == 0)
        {
            Problem = "Placed behind the icons, but Windows removed its \"layered\" style, so you may not see it.";
            _problemWindow = holder;
            return;
        }
        // Walk down the stack from the holder. Windows' wallpaper (WorkerW) should come after it.
        for (var below = GetWindow(holder, GW_HWNDNEXT); below != IntPtr.Zero; below = GetWindow(below, GW_HWNDNEXT))
            if (ClassOf(below) == "WorkerW") { ClearProblemFor(holder); return; }
        if (FindWindowEx(progman, IntPtr.Zero, "WorkerW", null) != IntPtr.Zero)
        {
            Problem = "Placed behind the icons, but Windows' own wallpaper is on top of it.";
            _problemWindow = holder;
        }
        else ClearProblemFor(holder);
    }

    // The window the problem message is about. When that same window is fine again, the message goes away.
    private static IntPtr _problemWindow;

    private static void ClearProblemFor(IntPtr window)
    {
        if (_problemWindow != window) return; // a different window still has a problem
        Problem = null;
        _problemWindow = IntPtr.Zero;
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
