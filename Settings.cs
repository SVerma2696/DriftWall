using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DriftWall;

/// <summary>How the picture fits the screen.</summary>
public enum FitMode
{
    Fill,    // fill the whole screen, cut off the edges if needed
    Fit,     // show the whole picture, add black bars if needed
    Stretch, // squish or pull the picture to the screen's shape
    Center,  // real size, in the middle
}

/// <summary>Where wallpapers go when you have more than one screen.</summary>
public enum ScreenMode
{
    Span,      // one wallpaper stretched across all screens
    PerScreen, // each screen gets its own wallpaper
}

/// <summary>Which video player to use.</summary>
public enum VideoEngine
{
    Automatic, // use mpv if libmpv-2.dll is there, otherwise the Windows player
    Windows,   // always use the player that comes with Windows
    Mpv,       // always try mpv
}

/// <summary>One file in your wallpaper library.</summary>
public sealed class LibraryEntry
{
    public string Path { get; set; } = "";
    public string? Credit { get; set; }        // who made it
    public string? License { get; set; }       // what you are allowed to do with it
    public string? SourceUrl { get; set; }     // where it came from
    public string? Cost { get; set; }          // "Light", "Medium" or "Heavy", after you measure it
    public string? CostDetails { get; set; }
    public string? OptimizedPath { get; set; } // a smaller copy made for your screen
    public string? LitePath { get; set; }      // an even smaller copy for battery time
    public long? FileSize { get; set; }        // how big the file was, so we can spot it again if it moves
    public string? Fingerprint { get; set; }   // a short code made from the file's start and end, to be sure a moved file is really this one
    public DateTime? MissingSince { get; set; } // when we first noticed the file was gone (empty while it is there)
}

/// <summary>Your normal Windows wallpaper, as it was before DriftWall first changed it.</summary>
public sealed class SavedWallpaper
{
    public string Path { get; set; } = "";   // the picture file ("" means a plain color)
    public string? Style { get; set; }       // how it fits: Windows' "WallpaperStyle" setting
    public string? Tile { get; set; }        // Windows' "TileWallpaper" setting
}

public sealed class AppSettings
{
    // Old versions saved only a list of paths. We still read it, then move it into Library.
    [JsonPropertyName("LibraryPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LegacyLibraryPaths { get; set; }

    public List<LibraryEntry> Library { get; set; } = [];

    // What is playing.
    public ScreenMode Mode { get; set; } = ScreenMode.Span;
    public string? ActivePath { get; set; }                                  // used in Span mode
    public Dictionary<string, string> ScreenPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase); // screen name -> file

    // How it plays.
    public FitMode Fit { get; set; } = FitMode.Fill;
    public bool SmoothLoops { get; set; } = false; // two players at once use more memory; "Fix the loop" fixes the seam in the file instead
    public VideoEngine Engine { get; set; } = VideoEngine.Automatic;

    // When to rest.
    public bool PauseOnFullscreen { get; set; } = true;
    public bool PauseOnMaximized { get; set; } = true;
    public bool PauseOnBattery { get; set; } = false;
    public int PauseBelowBatteryPercent { get; set; } = 0; // 0 means "don't"
    public bool PauseOnEnergySaver { get; set; } = true;
    public bool UseLiteCopyOnBattery { get; set; } = true;
    public bool UnloadWhenLockedOrScreenOff { get; set; } = true;
    public bool RespectReduceMotion { get; set; } = true;
    public bool SetStaticWallpaperWhenStopped { get; set; } = false;
    // Your Windows wallpaper from before DriftWall left a still picture, so it can be put back. Empty until then.
    public SavedWallpaper? OriginalWallpaper { get; set; }

    // The most memory all GIF wallpapers together may use for their pictures, in MB. Bigger GIFs get shrunk.
    public int GifMemoryLimitMb { get; set; } = 512;

    // Changing wallpapers by itself.
    public int ShuffleMinutes { get; set; } = 0; // 0 means "don't shuffle"
    public bool DayNightEnabled { get; set; }
    public string? DayPath { get; set; }
    public string? NightPath { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string DayStarts { get; set; } = "07:00";   // used when no location is set
    public string NightStarts { get; set; } = "19:00";

    // Folders we keep an eye on. New files there join the library.
    public List<string> WatchFolders { get; set; } = [];

    // Take wallpapers off the list after their file has been missing this many days. 0 means "never" (the default),
    // because files on a USB drive or in OneDrive can be gone for a while and come back.
    public int RemoveMissingAfterDays { get; set; } = 0;

    public LibraryEntry? Find(string? path) =>
        path is null ? null : Library.FirstOrDefault(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Loads and saves settings, and knows where DriftWall keeps its files.</summary>
public static class SettingsStore
{
    /// <summary>
    /// Portable mode: put an empty file named "portable.txt" next to DriftWall.exe.
    /// Then everything is kept in a "DriftWall-data" folder next to the .exe, so you can carry it on a USB stick.
    /// </summary>
    public static bool IsPortable { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    public static string DataFolder { get; } = IsPortable
        ? Path.Combine(AppContext.BaseDirectory, "DriftWall-data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriftWall");

    public static string SettingsPath => Path.Combine(DataFolder, "settings.json");

    /// <summary>When true, nothing is saved. Used by the self-test so it never touches your real settings.</summary>
    public static bool ReadOnly { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// If loading had a problem (and what DriftWall did about it), this says so in plain words. Otherwise null.
    /// The main window shows it once.
    /// </summary>
    public static string? LastLoadNote { get; private set; }

    public static AppSettings Load() => LoadFrom(SettingsPath);

    /// <summary>
    /// Reads the settings from <paramref name="path"/>. If that file is broken, it is kept as ".broken"
    /// and the backup (".bak", the version saved before it) is used instead. If both are broken, we start fresh.
    /// </summary>
    public static AppSettings LoadFrom(string path)
    {
        LastLoadNote = null;
        var backup = path + ".bak";
        AppSettings settings;
        if (TryRead(path, out var main)) settings = main ?? new();
        else
        {
            // The file is broken. Keep a copy so nothing is lost.
            try { File.Copy(path, path + ".broken", overwrite: true); } catch { }
            if (TryRead(backup, out var fromBackup) && fromBackup is not null)
            {
                settings = fromBackup;
                LastLoadNote = "Your settings file was damaged, so DriftWall used the backup from " +
                               $"{File.GetLastWriteTime(backup):d MMM yyyy, HH:mm}. The damaged file was kept as settings.json.broken.";
            }
            else
            {
                settings = new();
                LastLoadNote = "Your settings file was damaged and there was no good backup, so DriftWall started fresh. " +
                               "The damaged file was kept as settings.json.broken.";
            }
            Log.Info(LastLoadNote);
        }

        // Move the old list of paths into the new library.
        if (settings.LegacyLibraryPaths is { Count: > 0 } old)
        {
            foreach (var oldPath in old)
                if (settings.Find(oldPath) is null) settings.Library.Add(new LibraryEntry { Path = oldPath });
        }
        settings.LegacyLibraryPaths = null;
        settings.ScreenPaths = new Dictionary<string, string>(settings.ScreenPaths, StringComparer.OrdinalIgnoreCase);
        return settings;
    }

    /// <summary>
    /// Reads one settings file. True if it is fine (or simply not there yet, then <paramref name="settings"/> is null).
    /// False if it is there but broken.
    /// </summary>
    private static bool TryRead(string path, out AppSettings? settings)
    {
        settings = null;
        if (!File.Exists(path)) return true;
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json);
            return settings is not null;
        }
        catch (Exception ex)
        {
            Log.Error("Reading " + Path.GetFileName(path), ex);
            return false;
        }
    }

    public static void Save(AppSettings settings)
    {
        if (ReadOnly) return;
        SaveTo(settings, SettingsPath);
    }

    /// <summary>
    /// Saves safely: we write to a new file first and then swap it in.
    /// If the computer crashes halfway, the old file is still fine.
    /// The version we replace is kept as ".bak", a backup that Load uses if the main file ever breaks.
    /// </summary>
    public static void SaveTo(AppSettings settings, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        if (!File.Exists(path)) { File.Move(temp, path); return; }

        // Only keep the old file as the backup if it is a good one. A broken file would make a useless backup.
        if (TryRead(path, out var current) && current is not null) File.Replace(temp, path, path + ".bak");
        else File.Replace(temp, path, null);
    }
}
