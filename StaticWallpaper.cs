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

    /// <param name="pieces">Each picture and the part of the screen (real pixels) it belongs on.</param>
    public static bool Apply(IReadOnlyList<(BitmapSource Frame, RECT Area)> pieces, FitMode fit)
    {
        if (pieces.Count == 0) return false;
        try
        {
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
            var file = Path.Combine(SettingsStore.DataFolder, "still-wallpaper.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(file)) encoder.Save(stream);

            // "Span" means: one picture stretched over all screens, exactly like our big picture.
            using (var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop", writable: true))
            {
                key.SetValue("WallpaperStyle", "22");
                key.SetValue("TileWallpaper", "0");
            }
            return SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, file, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
        }
        catch { return false; }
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
