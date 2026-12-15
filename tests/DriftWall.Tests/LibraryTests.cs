using System.Text.Json;
using DriftWall;
using Xunit;

namespace DriftWall.Tests;

/// <summary>
/// Makes a fresh, empty folder for one test, and throws it away afterwards.
/// Tests only ever create and check files in here, never anywhere else on the PC.
/// </summary>
public sealed class TempFolder : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "DriftWallTests-" + Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Root);

    /// <summary>
    /// Makes a real file with <paramref name="size"/> bytes in it. Files with the same size and <paramref name="seed"/>
    /// have exactly the same bytes; a different seed gives different bytes.
    /// </summary>
    public string MakeFile(string relativePath, int size = 100, int? seed = null)
    {
        // GetFullPath writes the path the way Windows does (with \), so it matches paths Windows gives back.
        var path = Path.GetFullPath(Path.Combine(Root, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(seed ?? size).NextBytes(bytes); // the same "random" bytes every time
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { }
    }
}

public class RemovingTests
{
    /// <summary>Everything about a file we could notice changing: is it there, its bytes, its times.</summary>
    private static (bool Exists, byte[] Bytes, DateTime Written, DateTime Created) Snapshot(string path) =>
        (File.Exists(path), File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path), File.GetCreationTimeUtc(path));

    [Fact]
    public void Removing_never_deletes_moves_or_changes_the_original_files()
    {
        using var temp = new TempFolder();
        var video = temp.MakeFile("clips/sunset.mp4", 500);
        var gif = temp.MakeFile("clips/cat.gif", 300);
        var before = new[] { Snapshot(video), Snapshot(gif) };
        var filesBefore = Directory.GetFiles(temp.Root, "*", SearchOption.AllDirectories).OrderBy(f => f).ToList();

        var settings = new AppSettings();
        settings.Library.Add(new LibraryEntry { Path = video });
        settings.Library.Add(new LibraryEntry { Path = gif });
        settings.ActivePath = video;

        var record = LibraryLogic.Remove(settings, settings.Library.ToList());
        Assert.Empty(settings.Library);
        Assert.Equal(2, record.Count);

        // The files are exactly as they were: same place, same bytes, same times, nothing new, nothing gone.
        var after = new[] { Snapshot(video), Snapshot(gif) };
        for (int i = 0; i < before.Length; i++)
        {
            Assert.True(after[i].Exists);
            Assert.Equal(before[i].Bytes, after[i].Bytes);
            Assert.Equal(before[i].Written, after[i].Written);
            Assert.Equal(before[i].Created, after[i].Created);
        }
        Assert.Equal(filesBefore, Directory.GetFiles(temp.Root, "*", SearchOption.AllDirectories).OrderBy(f => f).ToList());

        // Undo doesn't touch them either.
        LibraryLogic.Undo(settings, record);
        Assert.Equal(before[0].Bytes, File.ReadAllBytes(video));
        Assert.Equal(before[1].Bytes, File.ReadAllBytes(gif));
    }

    [Fact]
    public void Removing_a_wallpaper_whose_file_is_missing_works_and_creates_nothing()
    {
        using var temp = new TempFolder();
        var gone = Path.Combine(temp.Root, "gone.mp4");
        var settings = new AppSettings();
        settings.Library.Add(new LibraryEntry { Path = gone });

        LibraryLogic.Remove(settings, settings.Library.ToList());

        Assert.Empty(settings.Library);
        Assert.False(File.Exists(gone));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Root));
    }

    [Fact]
    public void Removing_forgets_where_the_wallpaper_was_shown()
    {
        var settings = new AppSettings { Mode = ScreenMode.PerScreen };
        var entry = new LibraryEntry { Path = @"C:\clips\a.mp4" };
        settings.Library.Add(entry);
        settings.ScreenPaths[@"\\.\DISPLAY1"] = entry.Path;
        settings.DayPath = entry.Path;

        var record = LibraryLogic.Remove(settings, [entry]);

        Assert.True(record.WasInUse);
        Assert.Empty(settings.ScreenPaths);
        Assert.Null(settings.DayPath);
    }
}

public class UndoTests
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>A library with every kind of detail filled in, so we can see that Undo brings back all of it.</summary>
    private static AppSettings FullSettings()
    {
        var settings = new AppSettings { Mode = ScreenMode.PerScreen };
        for (int i = 0; i < 5; i++)
        {
            settings.Library.Add(new LibraryEntry
            {
                Path = $@"C:\clips\clip{i}.mp4",
                Credit = $"Maker {i}",
                License = "CC BY 4.0",
                SourceUrl = $"https://example.com/{i}",
                Cost = "Medium",
                CostDetails = "About 3% of the processor.",
                OptimizedPath = $@"C:\data\made\clip{i}-optimized.mp4",
                LitePath = $@"C:\data\made\clip{i}-lite.mp4",
                FileSize = 1000 + i,
                MissingSince = i == 3 ? new DateTime(2026, 1, 2, 3, 4, 5) : null,
            });
        }
        settings.ActivePath = @"C:\clips\clip1.mp4";
        settings.ScreenPaths[@"\\.\DISPLAY1"] = @"C:\clips\clip1.mp4";
        settings.ScreenPaths[@"\\.\DISPLAY2"] = @"C:\clips\clip3.mp4";
        settings.ScreenPaths[@"\\.\DISPLAY3"] = @"C:\clips\clip0.mp4";
        settings.DayPath = @"C:\clips\clip3.mp4";
        settings.NightPath = @"C:\clips\clip4.mp4";
        return settings;
    }

    // Compares two settings by turning them into text. The screen list is sorted first, because its order doesn't matter.
    private static string AsText(AppSettings settings)
    {
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        copy.ScreenPaths = settings.ScreenPaths.OrderBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value);
        return JsonSerializer.Serialize(copy, Json);
    }

    [Fact]
    public void Undo_puts_everything_back_exactly()
    {
        var settings = FullSettings();
        var before = AsText(settings);
        var originalOrder = settings.Library.ToList();

        // Take out three wallpapers that are not next to each other, including the ones on screens and day/night.
        var record = LibraryLogic.Remove(settings, [settings.Library[4], settings.Library[1], settings.Library[3]]);
        Assert.Equal(2, settings.Library.Count);
        Assert.NotEqual(before, AsText(settings));

        var restored = LibraryLogic.Undo(settings, record);

        Assert.Equal(3, restored.Count);
        Assert.Equal(before, AsText(settings));
        Assert.Equal(originalOrder, settings.Library); // the very same entries, in the very same order
    }

    [Fact]
    public void Undo_does_not_make_a_duplicate_if_the_file_was_added_again()
    {
        var settings = FullSettings();
        var removed = settings.Library[2];
        var record = LibraryLogic.Remove(settings, [removed]);
        settings.Library.Add(new LibraryEntry { Path = removed.Path }); // added again by hand meanwhile

        LibraryLogic.Undo(settings, record);

        Assert.Single(settings.Library, e => e.Path == removed.Path);
    }
}

public class RelinkTests
{
    /// <summary>
    /// A wallpaper whose file went missing. Like real life: the file existed, DriftWall wrote down its size and
    /// fingerprint, and then the file was gone from that spot.
    /// </summary>
    private static (AppSettings Settings, LibraryEntry Entry) MissingEntry(TempFolder temp, string name, int size)
    {
        var settings = new AppSettings();
        var original = temp.MakeFile(Path.Combine("old-place", name), size);
        var entry = new LibraryEntry
        {
            Path = original,
            Credit = "Someone",
            License = "Pexels License",
            SourceUrl = "https://example.com/clip",
            Cost = "Heavy",
        };
        settings.Library.Add(entry);
        LibraryLogic.UpdateMissingInfo(settings, DateTime.Now); // writes down its size and fingerprint
        File.Delete(original); // the test's own file: now it is "missing"
        return (settings, entry);
    }

    [Fact]
    public void Same_name_size_and_content_is_a_match()
    {
        using var temp = new TempFolder();
        var (settings, entry) = MissingEntry(temp, "sunday-yes.mp4", 400);
        var moved = temp.MakeFile("Wallpapers/sunday-yes.mp4", 400);

        Assert.Same(entry, LibraryLogic.FindMovedMatch(settings, moved));
    }

    [Fact]
    public void Same_name_and_size_but_different_content_is_not_a_match()
    {
        using var temp = new TempFolder();
        var (settings, _) = MissingEntry(temp, "sunday-yes.mp4", 400);
        var impostor = temp.MakeFile("Wallpapers/sunday-yes.mp4", 400, seed: 12345); // same name and size, other bytes

        Assert.Null(LibraryLogic.FindMovedMatch(settings, impostor));
    }

    [Fact]
    public void Fingerprint_is_the_same_for_the_same_bytes_and_different_for_different_bytes()
    {
        // The fingerprint reads the first and last 64 KB (these files are bigger than both together).
        using var temp = new TempFolder();
        var a = temp.MakeFile("a.mp4", 300_000, seed: 1);
        var b = temp.MakeFile("b.mp4", 300_000, seed: 2);
        Assert.NotEqual(LibraryLogic.Fingerprint(a), LibraryLogic.Fingerprint(b));
        Assert.Equal(LibraryLogic.Fingerprint(a), LibraryLogic.Fingerprint(temp.MakeFile("c.mp4", 300_000, seed: 1)));
    }

    [Fact]
    public void Same_name_but_different_size_is_not_a_match()
    {
        using var temp = new TempFolder();
        var (settings, _) = MissingEntry(temp, "sunday-yes.mp4", 400);
        var other = temp.MakeFile("Wallpapers/sunday-yes.mp4", 401);

        Assert.Null(LibraryLogic.FindMovedMatch(settings, other));
    }

    [Fact]
    public void Same_size_but_different_name_is_not_a_match()
    {
        using var temp = new TempFolder();
        var (settings, _) = MissingEntry(temp, "sunday-yes.mp4", 400);
        var other = temp.MakeFile("Wallpapers/monday-no.mp4", 400);

        Assert.Null(LibraryLogic.FindMovedMatch(settings, other));
    }

    [Fact]
    public void Unknown_size_is_never_a_match()
    {
        using var temp = new TempFolder();
        var (settings, entry) = MissingEntry(temp, "image0.gif", 400);
        entry.FileSize = null; // added before DriftWall remembered sizes
        var moved = temp.MakeFile("Wallpapers/image0.gif", 400);

        Assert.Null(LibraryLogic.FindMovedMatch(settings, moved));
    }

    [Fact]
    public void A_wallpaper_whose_file_is_still_there_is_not_matched()
    {
        using var temp = new TempFolder();
        var settings = new AppSettings();
        var original = temp.MakeFile("a/clip.mp4", 400);
        settings.Library.Add(new LibraryEntry { Path = original, FileSize = 400 });
        var copy = temp.MakeFile("b/clip.mp4", 400);

        Assert.Null(LibraryLogic.FindMovedMatch(settings, copy));
    }

    [Fact]
    public void Relinking_keeps_notes_and_screens_and_clears_the_heaviness_label()
    {
        using var temp = new TempFolder();
        var (settings, entry) = MissingEntry(temp, "clip.mp4", 400);
        var oldPath = entry.Path;
        settings.Mode = ScreenMode.PerScreen;
        settings.ScreenPaths[@"\\.\DISPLAY5"] = oldPath;
        settings.NightPath = oldPath;
        var moved = temp.MakeFile("Wallpapers/clip.mp4", 400);

        LibraryLogic.Relink(settings, entry, moved, keepCopies: true);

        Assert.Equal(moved, entry.Path);
        Assert.Equal("Someone", entry.Credit);
        Assert.Equal("Pexels License", entry.License);
        Assert.Equal("https://example.com/clip", entry.SourceUrl);
        Assert.Null(entry.Cost);
        Assert.Equal(moved, settings.ScreenPaths[@"\\.\DISPLAY5"]);
        Assert.Equal(moved, settings.NightPath);
        Assert.True(File.Exists(moved)); // relinking doesn't move or change the file
    }
}

public class MissingTooLongTests
{
    [Fact]
    public void Only_wallpapers_missing_longer_than_the_limit_are_picked()
    {
        var now = new DateTime(2026, 12, 5, 12, 0, 0);
        var settings = new AppSettings();
        var old = new LibraryEntry { Path = @"Z:\nowhere\old.mp4", MissingSince = now.AddDays(-31) };
        var recent = new LibraryEntry { Path = @"Z:\nowhere\recent.mp4", MissingSince = now.AddDays(-5) };
        var never = new LibraryEntry { Path = @"Z:\nowhere\never.mp4" };
        settings.Library.AddRange([old, recent, never]);

        Assert.Equal(new[] { old }, LibraryLogic.MissingTooLong(settings, now, 30));
        Assert.Empty(LibraryLogic.MissingTooLong(settings, now, 0)); // 0 means the setting is off
    }

    [Fact]
    public void Missing_date_is_set_when_a_file_goes_and_cleared_when_it_comes_back()
    {
        using var temp = new TempFolder();
        var path = temp.MakeFile("clip.mp4", 50);
        var settings = new AppSettings();
        var entry = new LibraryEntry { Path = path };
        settings.Library.Add(entry);
        var now = new DateTime(2026, 12, 5);

        LibraryLogic.UpdateMissingInfo(settings, now);
        Assert.Equal(50, entry.FileSize);
        Assert.Null(entry.MissingSince);

        var bytes = File.ReadAllBytes(path);
        File.Delete(path); // the test's own file, in the test's own folder
        LibraryLogic.UpdateMissingInfo(settings, now);
        Assert.Equal(now, entry.MissingSince);

        File.WriteAllBytes(path, bytes);
        LibraryLogic.UpdateMissingInfo(settings, now.AddDays(3));
        Assert.Null(entry.MissingSince);
    }
}

public class CopyCleanupTests
{
    [Theory]
    [InlineData(@"made\..\settings.json")]          // climbs out with ".."
    [InlineData(@"made\sub\..\..\clips\mine.mp4")]  // climbs out further
    [InlineData(@"made2\copy.mp4")]                 // a folder whose name only starts the same
    [InlineData(@"made")]                           // the made folder itself
    [InlineData(@"clips\mine.mp4")]                 // somewhere else entirely
    public void Paths_outside_the_made_folder_are_refused(string relative)
    {
        using var temp = new TempFolder();
        var made = Path.Combine(temp.Root, "made");
        Assert.False(LibraryLogic.IsInsideFolder(Path.Combine(temp.Root, relative), made));
    }

    [Theory]
    [InlineData(@"made\..\x.mp4")] // half paths are refused, even ones that look inside
    [InlineData(@"made\x.mp4")]
    [InlineData("")]
    [InlineData(null)]
    public void Half_paths_and_empty_paths_are_refused(string? path)
    {
        Assert.False(LibraryLogic.IsInsideFolder(path, @"C:\data\made"));
    }

    [Fact]
    public void A_path_really_inside_the_made_folder_is_allowed()
    {
        using var temp = new TempFolder();
        var made = Path.Combine(temp.Root, "made");
        Assert.True(LibraryLogic.IsInsideFolder(Path.Combine(made, "clip-optimized.mp4"), made));
        Assert.True(LibraryLogic.IsInsideFolder(Path.Combine(made, "x", "..", "clip.mp4"), made)); // ".." that stays inside
    }

    [Fact]
    public void Delete_refuses_files_outside_the_made_folder_and_leaves_them_alone()
    {
        using var temp = new TempFolder();
        var made = Path.Combine(temp.Root, "made");
        var mine = temp.MakeFile("clips/mine.mp4", 200);
        var settingsFile = temp.MakeFile("settings.json", 20);
        var lookalike = temp.MakeFile("made2/copy.mp4", 20);
        Directory.CreateDirectory(made);
        var tricks = new[]
        {
            mine,
            Path.Combine(made, "..", "settings.json"),
            Path.Combine(made, "..", "clips", "mine.mp4"),
            lookalike,
        };

        var result = LibraryLogic.DeleteCopies(new AppSettings(), tricks, made);

        Assert.Equal(0, result.Deleted);
        Assert.Equal(tricks.Length, result.Refused.Count);
        Assert.True(File.Exists(mine));
        Assert.True(File.Exists(settingsFile));
        Assert.True(File.Exists(lookalike));
    }

    [Fact]
    public void Delete_never_removes_a_copy_another_wallpaper_still_uses()
    {
        using var temp = new TempFolder();
        var made = Path.Combine(temp.Root, "made");
        var shared = temp.MakeFile("made/clip-optimized.mp4", 100);
        var settings = new AppSettings();
        settings.Library.Add(new LibraryEntry { Path = temp.MakeFile("clips/clip.mp4"), OptimizedPath = shared });

        var result = LibraryLogic.DeleteCopies(settings, [shared], made);

        Assert.Equal(0, result.Deleted);
        Assert.True(File.Exists(shared));
    }

    [Fact]
    public void Copies_of_removed_wallpapers_are_found_and_deleted_but_originals_are_not()
    {
        using var temp = new TempFolder();
        var made = Path.Combine(temp.Root, "made");
        var original = temp.MakeFile("clips/clip.mp4", 300);
        var optimized = temp.MakeFile("made/clip-optimized.mp4", 100);
        var lite = temp.MakeFile("made/clip-lite.mp4", 50);
        var settings = new AppSettings();
        var entry = new LibraryEntry { Path = original, OptimizedPath = optimized, LitePath = lite };
        settings.Library.Add(entry);

        var record = LibraryLogic.Remove(settings, [entry]);
        var copies = LibraryLogic.CopiesOf(settings, record.Entries, made);
        Assert.Equal(2, copies.Count);
        Assert.DoesNotContain(original, copies);

        var result = LibraryLogic.DeleteCopies(settings, copies, made);

        Assert.Equal(2, result.Deleted);
        Assert.Equal(150, result.BytesFreed);
        Assert.False(File.Exists(optimized));
        Assert.False(File.Exists(lite));
        Assert.True(File.Exists(original)); // the user's own file is still there

        // Undo still brings the wallpaper back, even though its copies are gone.
        LibraryLogic.Undo(settings, record);
        Assert.Same(entry, Assert.Single(settings.Library));
    }

    [Fact]
    public void Unused_copies_are_only_files_in_the_made_folder_that_nothing_uses()
    {
        using var temp = new TempFolder();
        var made = Path.Combine(temp.Root, "made");
        var used = temp.MakeFile("made/used-optimized.mp4");
        var unused = temp.MakeFile("made/old-pingpong.mp4");
        temp.MakeFile("clips/not-in-made.mp4");
        var settings = new AppSettings();
        settings.Library.Add(new LibraryEntry { Path = temp.MakeFile("clips/used.mp4"), OptimizedPath = used });

        Assert.Equal(new[] { unused }, LibraryLogic.UnusedCopies(settings, made));
    }
}
