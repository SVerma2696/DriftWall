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
    public DateTime? MissingSince { get; set; } // when we first noticed the file was gone (empty while it is there)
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

    public static AppSettings Load()
    {
        AppSettings settings;
        try
        {
            settings = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), Json) ?? new()
                : new();
        }
        catch
        {
            // The file is broken. Keep a copy so nothing is lost, and start fresh.
            try { File.Copy(SettingsPath, SettingsPath + ".broken", overwrite: true); } catch { }
            settings = new();
        }

        // Move the old list of paths into the new library.
        if (settings.LegacyLibraryPaths is { Count: > 0 } old)
        {
            foreach (var path in old)
                if (settings.Find(path) is null) settings.Library.Add(new LibraryEntry { Path = path });
        }
        settings.LegacyLibraryPaths = null;
        settings.ScreenPaths = new Dictionary<string, string>(settings.ScreenPaths, StringComparer.OrdinalIgnoreCase);
        return settings;
    }

    /// <summary>
    /// Saves safely: we write to a new file first and then swap it in.
    /// If the computer crashes halfway, the old file is still fine.
    /// </summary>
    public static void Save(AppSettings settings)
    {
        if (ReadOnly) return;
        Directory.CreateDirectory(DataFolder);
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        if (File.Exists(SettingsPath)) File.Replace(temp, SettingsPath, null);
        else File.Move(temp, SettingsPath);
    }
}
