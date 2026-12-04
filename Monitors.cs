using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>One screen. Sizes are in real pixels.</summary>
public sealed record MonitorInfo(IntPtr Handle, string DeviceName, RECT Bounds, bool IsPrimary, int Number)
{
    public string Label => $"Screen {Number} ({Bounds.Width}×{Bounds.Height}{(IsPrimary ? ", main" : "")})";
}

public static class Monitors
{
    /// <summary>Asks Windows for every screen, main screen first.</summary>
    public static List<MonitorInfo> All()
    {
        var found = new List<(IntPtr Handle, string Device, RECT Bounds, bool Primary)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(monitor, ref info))
                found.Add((monitor, info.szDevice, info.rcMonitor, (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
            return true;
        }, IntPtr.Zero);

        // Number the screens left to right, but keep the main one first in the list.
        var numbered = found.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top)
            .Select((m, i) => new MonitorInfo(m.Handle, m.Device, m.Bounds, m.Primary, i + 1)).ToList();
        return numbered.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Number).ToList();
    }

    /// <summary>The big box that holds all screens together.</summary>
    public static RECT VirtualScreen()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN), y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        return new RECT
        {
            Left = x, Top = y,
            Right = x + Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
            Bottom = y + Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)),
        };
    }
}
