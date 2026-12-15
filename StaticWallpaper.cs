using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using static DriftWall.NativeMethods;

namespace DriftWall;

/// <summary>
/// Sets a still picture as the real Windows wallpaper.
/// We use it to leave the last moving frame behind when DriftWall stops, so the desktop
/// does not suddenly jump back to your old wallpaper. Then the player can close and use no memory.
/// </summary>
internal static class StaticWallpaper
{
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    private const string DesktopKey = @"Control Panel\Desktop";
    private static string StillFile => Path.Combine(SettingsStore.DataFolder, "still-wallpaper.png");

    /// <param name="pieces">Each picture and the part of the screen (real pixels) it belongs on.</param>
    /// <param name="settings">Where your own Windows wallpaper is remembered (the first time only), so it can be put back.</param>
    public static bool Apply(IReadOnlyList<(BitmapSource Frame, RECT Area)> pieces, FitMode fit, AppSettings settings)
    {
        if (pieces.Count == 0) return false;
        try
        {
            RememberOriginal(settings);

            // Make one big picture the size of all screens together, and paint each piece in its spot.
            var all = Monitors.VirtualScreen();
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, all.Width, all.Height));
                foreach (var (frame, area) in pieces)
                {
                    var box = new Rect(area.Left - all.Left, area.Top - all.Top, area.Width, area.Height);
                    dc.PushClip(new RectangleGeometry(box));
                    dc.DrawImage(frame, FitInto(frame, box, fit));
                    dc.Pop();
                }
            }
            var bitmap = new RenderTargetBitmap(all.Width, all.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);

            Directory.CreateDirectory(SettingsStore.DataFolder);
            var file = StillFile;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(file)) encoder.Save(stream);

            // "Span" means: one picture stretched over all screens, exactly like our big picture.
            using (var key = Registry.CurrentUser.CreateSubKey(DesktopKey, writable: true))
            {
                key.SetValue("WallpaperStyle", "22");
                key.SetValue("TileWallpaper", "0");
            }
            return SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, file, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
        }
        catch (Exception ex)
        {
            Log.Error("Leaving a still picture as the Windows wallpaper", ex);
            return false;
        }
    }

    /// <summary>
    /// The first time DriftWall changes your Windows wallpaper, it writes down what you had (the picture and how it fits),
    /// and keeps a copy of the picture in DriftWall's folder, in case Windows' own copy gets replaced.
    /// </summary>
    private static void RememberOriginal(AppSettings settings)
    {
        if (settings.OriginalWallpaper is not null) return; // already remembered; don't overwrite it with our own picture
        using var key = Registry.CurrentUser.OpenSubKey(DesktopKey);
        var path = key?.GetValue("Wallpaper") as string ?? "";
        if (string.Equals(path, StillFile, StringComparison.OrdinalIgnoreCase)) return; // that's ours, not yours

        var saved = new SavedWallpaper
        {
            Path = path,
            Style = key?.GetValue("WallpaperStyle") as string,
            Tile = key?.GetValue("TileWallpaper") as string,
        };
        if (File.Exists(path))
        {
            // Windows often points at its own copy ("TranscodedWallpaper"), which gets replaced by our picture.
            // So keep our own copy of your picture too.
            try
            {
                Directory.CreateDirectory(SettingsStore.DataFolder);
                var backup = Path.Combine(SettingsStore.DataFolder, "original-wallpaper" + Path.GetExtension(path));
                File.Copy(path, backup, overwrite: true);
                saved.Path = backup;
            }
            catch (Exception ex) { Log.Error("Keeping a copy of your Windows wallpaper", ex); } // then we keep just its path
        }
        settings.OriginalWallpaper = saved;
        Log.Info("Remembered your Windows wallpaper: " + path);
    }

    /// <summary>Puts back the Windows wallpaper you had before DriftWall first changed it.</summary>
    /// <returns>False if there is nothing to put back, or it didn't work.</returns>
    public static bool RestoreOriginal(AppSettings settings)
    {
        if (settings.OriginalWallpaper is not { } original) return false;
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(DesktopKey, writable: true))
            {
                if (original.Style is not null) key.SetValue("WallpaperStyle", original.Style);
                if (original.Tile is not null) key.SetValue("TileWallpaper", original.Tile);
            }
            // An empty path means you had a plain color, which Windows shows when there is no picture.
            var path = File.Exists(original.Path) ? original.Path : "";
            if (!SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, path, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE)) return false;
            settings.OriginalWallpaper = null; // done; next time, whatever you have then is remembered again
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Putting back your Windows wallpaper", ex);
            return false;
        }
    }

    /// <summary>Works out where the picture goes inside the box, the same way the player shows it.</summary>
    private static Rect FitInto(BitmapSource frame, Rect box, FitMode fit)
    {
        double w = frame.PixelWidth, h = frame.PixelHeight;
        if (fit == FitMode.Stretch || w <= 0 || h <= 0) return box;
        double scale = fit switch
        {
            FitMode.Fit => Math.Min(box.Width / w, box.Height / h),
            FitMode.Center => 1.0,
            _ => Math.Max(box.Width / w, box.Height / h), // Fill
        };
        double sw = w * scale, sh = h * scale;
        return new Rect(box.X + (box.Width - sw) / 2, box.Y + (box.Height - sh) / 2, sw, sh);
    }
}
