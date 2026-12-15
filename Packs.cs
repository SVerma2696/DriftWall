using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace DriftWall;

/// <summary>
/// Packs: a .zip with a wallpaper, how it should look, and who made it.
/// There is no shop, so packs are how people share wallpapers (on GitHub, Reddit, Discord...).
///
/// A pack comes from someone else, so we don't trust it:
///  - we only ever write one file, with a plain name, into DriftWall's own "packs" folder;
///  - the wallpaper may be at most 2 GB, and the info file at most 64 KB;
///  - we count every byte while unpacking, because a zip can lie about how big its files are;
///  - we check there is room on the disk first, and unpack into a temporary file until it is complete.
/// </summary>
public static class Packs
{
    public const string DialogFilter = "DriftWall pack (*.zip)|*.zip";
    private const string InfoFile = "driftwall-pack.json";
    public const long MaxWallpaperBytes = 2L * 1024 * 1024 * 1024;
    public const long MaxInfoBytes = 64 * 1024;
    private const long SpareDiskBytes = 200L * 1024 * 1024; // always leave a little room on the disk

    private sealed record PackInfo(string Name, string File, string? Credit, string? License, string? SourceUrl, FitMode Fit);

    public static void Export(LibraryEntry entry, string zipPath, FitMode fit)
    {
        if (!File.Exists(entry.Path)) throw new FileNotFoundException("The wallpaper file is missing.", entry.Path);
        if (File.Exists(zipPath)) File.Delete(zipPath);

        var fileName = Path.GetFileName(entry.Path);
        var info = new PackInfo(Path.GetFileNameWithoutExtension(entry.Path), fileName, entry.Credit, entry.License, entry.SourceUrl, fit);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        zip.CreateEntryFromFile(entry.Path, fileName, CompressionLevel.NoCompression); // videos are already squeezed
        using (var writer = new StreamWriter(zip.CreateEntry(InfoFile).Open()))
            writer.Write(JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        using (var writer = new StreamWriter(zip.CreateEntry("CREDITS.txt").Open()))
            writer.Write($"Wallpaper: {info.Name}\nMade by: {entry.Credit ?? "(not given)"}\n" +
                         $"License: {entry.License ?? "(not given)"}\nSource: {entry.SourceUrl ?? "(not given)"}\n\n" +
                         "Shared with DriftWall. Please respect the license above.\n");
    }

    /// <summary>Opens a pack, copies its wallpaper into DriftWall's folder, and returns it as a library entry.</summary>
    /// <param name="intoFolder">Where packs are unpacked. Leave empty for DriftWall's own "packs" folder (the tests pick their own).</param>
    public static (LibraryEntry Entry, FitMode Fit) Import(string zipPath, string? intoFolder = null)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var infoEntry = zip.GetEntry(InfoFile) ?? throw new InvalidDataException("This .zip is not a DriftWall pack.");
        if (infoEntry.Length > MaxInfoBytes) throw new InvalidDataException("The pack's info file is far too big, so DriftWall won't open it.");
        PackInfo info;
        try
        {
            using var stream = new MemoryStream();
            using (var source = infoEntry.Open()) CopyLimited(source, stream, MaxInfoBytes);
            stream.Position = 0;
            info = JsonSerializer.Deserialize<PackInfo>(stream) ?? throw new InvalidDataException("The pack's info file is broken.");
        }
        catch (JsonException) { throw new InvalidDataException("The pack's info file is broken."); }

        // Only take the plain file name, so a sneaky pack can't write files anywhere else.
        var fileName = Path.GetFileName(info.File ?? "");
        if (!MediaFiles.IsMedia(fileName)) throw new InvalidDataException("The pack does not hold a GIF or video.");
        var media = zip.GetEntry(info.File!) ?? zip.Entries.FirstOrDefault(e => e.Name == fileName)
                    ?? throw new InvalidDataException("The wallpaper file is missing from the pack.");
        if (media.Length > MaxWallpaperBytes)
            throw new InvalidDataException($"The wallpaper in this pack is bigger than {MaxWallpaperBytes / (1024 * 1024 * 1024)} GB, so DriftWall won't unpack it.");

        // A folder name with a short code from the pack's full path, so two packs with the same name don't mix.
        var folder = Path.Combine(intoFolder ?? Path.Combine(SettingsStore.DataFolder, "packs"), MediaTools.UniqueName(zipPath));
        Directory.CreateDirectory(folder);
        CheckDiskSpace(folder, media.Length);

        var target = Path.Combine(folder, fileName);
        var temp = target + ".partial";
        try
        {
            using (var source = media.Open())
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write))
                // Never more than the zip says the file is (and never more than the limit), even if the zip lied.
                CopyLimited(source, output, Math.Min(media.Length, MaxWallpaperBytes));
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { } // a half-unpacked file is never left behind
        }
        var entry = new LibraryEntry { Path = target, Credit = info.Credit, License = info.License, SourceUrl = info.SourceUrl };
        return (entry, info.Fit);
    }

    /// <summary>Copies at most <paramref name="limit"/> bytes. If there is more, it stops and says the pack is broken.</summary>
    private static void CopyLimited(Stream source, Stream destination, long limit)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > limit) throw new InvalidDataException("The pack holds more data than it says it does, so DriftWall stopped unpacking it.");
            destination.Write(buffer, 0, read);
        }
    }

    private static void CheckDiskSpace(string folder, long needed)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (root is null) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < needed + SpareDiskBytes)
                throw new IOException($"There isn't enough free space on {drive.Name} to unpack this wallpaper.");
        }
        catch (ArgumentException) { /* a network folder; we can't check, so just try */ }
    }
}
