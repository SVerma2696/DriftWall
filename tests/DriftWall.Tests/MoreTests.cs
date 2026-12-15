using System.IO.Compression;
using System.Text;
using DriftWall;
using Xunit;

namespace DriftWall.Tests;

/// <summary>Saving and loading settings, including getting them back from the backup when the file breaks.</summary>
public class SettingsTests
{
    [Fact]
    public void Settings_come_back_the_same_after_saving()
    {
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Root, "settings.json");
        var settings = new AppSettings { Fit = FitMode.Center, ShuffleMinutes = 15, GifMemoryLimitMb = 256 };
        settings.Library.Add(new LibraryEntry { Path = @"C:\clips\a.mp4", Credit = "Me", Fingerprint = "ABC" });

        SettingsStore.SaveTo(settings, file);
        var loaded = SettingsStore.LoadFrom(file);

        Assert.Null(SettingsStore.LastLoadNote);
        Assert.Equal(FitMode.Center, loaded.Fit);
        Assert.Equal(15, loaded.ShuffleMinutes);
        Assert.Equal(256, loaded.GifMemoryLimitMb);
        Assert.Equal("ABC", Assert.Single(loaded.Library).Fingerprint);
    }

    [Fact]
    public void Saving_again_keeps_the_last_good_version_as_a_backup()
    {
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Root, "settings.json");
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 1 }, file);
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 2 }, file);

        Assert.True(File.Exists(file + ".bak"));
        Assert.Equal(1, SettingsStore.LoadFrom(file + ".bak").ShuffleMinutes);
        Assert.Equal(2, SettingsStore.LoadFrom(file).ShuffleMinutes);
    }

    [Fact]
    public void A_broken_settings_file_is_kept_and_the_backup_is_used()
    {
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Root, "settings.json");
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 7 }, file);
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 8 }, file);
        File.WriteAllText(file, "{ this is not valid"); // something broke the file

        var loaded = SettingsStore.LoadFrom(file);

        Assert.Equal(7, loaded.ShuffleMinutes); // from the backup
        Assert.NotNull(SettingsStore.LastLoadNote);
        Assert.Equal("{ this is not valid", File.ReadAllText(file + ".broken")); // nothing lost
    }

    [Fact]
    public void A_broken_file_with_no_backup_starts_fresh()
    {
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Root, "settings.json");
        File.WriteAllText(file, "nonsense");

        var loaded = SettingsStore.LoadFrom(file);

        Assert.Empty(loaded.Library);
        Assert.NotNull(SettingsStore.LastLoadNote);
        Assert.True(File.Exists(file + ".broken"));
    }

    [Fact]
    public void A_broken_file_never_becomes_the_backup()
    {
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Root, "settings.json");
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 3 }, file);
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 4 }, file); // the backup now holds 3
        File.WriteAllText(file, "broken");
        SettingsStore.SaveTo(new AppSettings { ShuffleMinutes = 5 }, file); // must not swap "broken" into the backup

        Assert.Equal(3, SettingsStore.LoadFrom(file + ".bak").ShuffleMinutes);
    }
}

/// <summary>Packs come from other people, so opening one must be safe.</summary>
public class PackTests
{
    [Fact]
    public void A_pack_comes_back_with_its_credit_and_license()
    {
        using var temp = new TempFolder();
        var clip = temp.MakeFile("clips/sunset.mp4", 5000);
        var zip = Path.Combine(temp.Root, "sunset-pack.zip");
        Packs.Export(new LibraryEntry { Path = clip, Credit = "Ana", License = "CC BY 4.0", SourceUrl = "https://example.com" }, zip, FitMode.Fit);

        var (entry, fit) = Packs.Import(zip, Path.Combine(temp.Root, "packs"));

        Assert.Equal("Ana", entry.Credit);
        Assert.Equal("CC BY 4.0", entry.License);
        Assert.Equal(FitMode.Fit, fit);
        Assert.Equal(File.ReadAllBytes(clip), File.ReadAllBytes(entry.Path));
        Assert.StartsWith(Path.Combine(temp.Root, "packs"), entry.Path);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(entry.Path)!, "*.partial")); // nothing half-done left behind
    }

    [Fact]
    public void A_pack_cannot_write_outside_the_packs_folder()
    {
        using var temp = new TempFolder();
        var zip = Path.Combine(temp.Root, "sneaky.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Write(archive, "driftwall-pack.json",
                "{\"Name\":\"x\",\"File\":\"..\\\\..\\\\..\\\\evil.mp4\",\"Credit\":null,\"License\":null,\"SourceUrl\":null,\"Fit\":0}");
            Write(archive, @"..\..\..\evil.mp4", "not really a video");
        }

        var (entry, _) = Packs.Import(zip, Path.Combine(temp.Root, "packs"));

        // Only the plain name "evil.mp4" is used, inside the packs folder.
        Assert.True(LibraryLogic.IsInsideFolder(entry.Path, Path.Combine(temp.Root, "packs")));
        Assert.Equal("evil.mp4", Path.GetFileName(entry.Path));
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(temp.Root, "packs", "..", "..", "..", "evil.mp4"))));
    }

    [Fact]
    public void A_zip_that_is_not_a_pack_is_refused()
    {
        using var temp = new TempFolder();
        var zip = Path.Combine(temp.Root, "random.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) Write(archive, "hello.txt", "hi");

        Assert.Throws<InvalidDataException>(() => Packs.Import(zip, Path.Combine(temp.Root, "packs")));
    }

    [Fact]
    public void A_pack_without_a_video_or_gif_is_refused()
    {
        using var temp = new TempFolder();
        var zip = Path.Combine(temp.Root, "notmedia.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Write(archive, "driftwall-pack.json", "{\"Name\":\"x\",\"File\":\"run-me.exe\",\"Fit\":0}");
            Write(archive, "run-me.exe", "MZ");
        }

        Assert.Throws<InvalidDataException>(() => Packs.Import(zip, Path.Combine(temp.Root, "packs")));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "packs")) &&
                     Directory.EnumerateFiles(Path.Combine(temp.Root, "packs"), "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void A_huge_info_file_is_refused()
    {
        using var temp = new TempFolder();
        var zip = Path.Combine(temp.Root, "huge.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            Write(archive, "driftwall-pack.json", new string(' ', (int)Packs.MaxInfoBytes + 10)); // squeezes tiny, unpacks big

        Assert.Throws<InvalidDataException>(() => Packs.Import(zip, Path.Combine(temp.Root, "packs")));
    }

    [Fact]
    public void A_broken_info_file_gives_a_clear_error()
    {
        using var temp = new TempFolder();
        var zip = Path.Combine(temp.Root, "broken.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) Write(archive, "driftwall-pack.json", "{ not json");

        Assert.Throws<InvalidDataException>(() => Packs.Import(zip, Path.Combine(temp.Root, "packs")));
    }

    private static void Write(ZipArchive archive, string name, string text)
    {
        using var stream = archive.CreateEntry(name).Open();
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }
}

/// <summary>Sunrise and sunset, and day/night at fixed times.</summary>
public class SunTimesTests
{
    [Fact]
    public void New_York_in_June_has_sunrise_and_sunset_at_the_right_times()
    {
        // Real values for 21 June 2026 in New York: sunrise about 09:25 UTC, sunset about 00:31 UTC the next day.
        var (rise, set) = SunTimes.For(new DateTime(2026, 6, 21), 40.71, -74.01);

        Assert.NotNull(rise);
        Assert.NotNull(set);
        var riseUtc = rise!.Value.ToUniversalTime();
        var setUtc = set!.Value.ToUniversalTime();
        Assert.InRange(riseUtc, new DateTime(2026, 6, 21, 9, 15, 0), new DateTime(2026, 6, 21, 9, 35, 0));
        Assert.InRange(setUtc, new DateTime(2026, 6, 22, 0, 20, 0), new DateTime(2026, 6, 22, 0, 45, 0));
    }

    [Theory]
    [InlineData(6)]  // midnight sun: the sun never sets
    [InlineData(12)] // polar night: the sun never rises
    public void Far_north_has_days_without_sunrise_or_sunset(int month)
    {
        var (rise, set) = SunTimes.For(new DateTime(2026, month, 21), 69.65, 18.96); // Tromsø, Norway
        Assert.Null(rise);
        Assert.Null(set);
    }

    [Fact]
    public void Polar_summer_counts_as_day_and_polar_winter_as_night()
    {
        var settings = new AppSettings { Latitude = 69.65, Longitude = 18.96 };
        Assert.True(SunTimes.IsDay(settings, new DateTime(2026, 6, 21, 2, 0, 0)));
        Assert.False(SunTimes.IsDay(settings, new DateTime(2026, 12, 21, 12, 0, 0)));
    }

    [Theory]
    [InlineData("07:00", "19:00", 12, true)]
    [InlineData("07:00", "19:00", 20, false)]
    [InlineData("07:00", "19:00", 6, false)]
    [InlineData("22:00", "06:00", 23, true)] // "day" can go past midnight, for night-shift workers
    [InlineData("22:00", "06:00", 12, false)]
    public void Fixed_times_decide_day_and_night(string dayStarts, string nightStarts, int hour, bool isDay)
    {
        var settings = new AppSettings { DayStarts = dayStarts, NightStarts = nightStarts };
        Assert.Equal(isDay, SunTimes.IsDay(settings, new DateTime(2026, 3, 1, hour, 0, 0)));
    }
}

/// <summary>FFmpeg's results are made under a temporary name and only then renamed, so a failed job breaks nothing.</summary>
public class SafeOutputTests
{
    [Fact]
    public void Temporary_names_sit_next_to_the_real_file_and_never_clash()
    {
        var final = @"C:\data\made\clip-optimized.mp4";
        var a = MediaTools.TempNameFor(final);
        var b = MediaTools.TempNameFor(final);

        Assert.Equal(@"C:\data\made", Path.GetDirectoryName(a));
        Assert.Equal(".mp4", Path.GetExtension(a));
        Assert.Contains(".partial-", a);
        Assert.NotEqual(a, b);
        Assert.NotEqual(final, a);
    }

    [Fact]
    public void A_finished_file_replaces_the_old_copy()
    {
        using var temp = new TempFolder();
        var final = temp.MakeFile("made/clip-optimized.mp4", 100, seed: 1);
        var fresh = temp.MakeFile("made/clip-optimized.partial-x.mp4", 200, seed: 2);
        var freshBytes = File.ReadAllBytes(fresh);

        var result = MediaTools.MoveIntoPlace(fresh, final);

        Assert.Equal(final, result);
        Assert.Equal(freshBytes, File.ReadAllBytes(final));
        Assert.False(File.Exists(fresh));
    }

    [Fact]
    public void If_the_old_copy_is_in_use_the_new_one_gets_another_name_and_the_old_one_is_untouched()
    {
        using var temp = new TempFolder();
        var final = temp.MakeFile("made/clip-optimized.mp4", 100, seed: 1);
        var oldBytes = File.ReadAllBytes(final);
        var fresh = temp.MakeFile("made/clip-optimized.partial-x.mp4", 200, seed: 2);

        string result;
        using (new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.None)) // like a player that has it open
            result = MediaTools.MoveIntoPlace(fresh, final);

        Assert.NotEqual(final, result);
        Assert.True(File.Exists(result));
        Assert.Equal(oldBytes, File.ReadAllBytes(final));
    }

    [Fact]
    public void Two_files_with_the_same_name_in_different_folders_get_different_copy_names()
    {
        Assert.NotEqual(MediaTools.UniqueName(@"C:\a\IMG_0001.mp4"), MediaTools.UniqueName(@"C:\b\IMG_0001.mp4"));
        // Windows doesn't care about capital letters in paths, so the short code doesn't either.
        Assert.Equal(MediaTools.ShortCode(@"C:\a\IMG_0001.mp4"), MediaTools.ShortCode(@"c:\A\img_0001.mp4"));
    }
}
