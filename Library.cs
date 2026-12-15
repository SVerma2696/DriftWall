using System.IO;

namespace DriftWall;

// The wallpaper library's rules, with no windows or buttons in here.
// The app uses this class, and so do the tests in tests/DriftWall.Tests, so the two always agree.
//
// The most important rule: nothing in here ever deletes, moves or renames one of YOUR files.
// Removing a wallpaper only takes its line out of DriftWall's list (settings.json).
// The only files this class can delete are copies DriftWall made itself, inside its own "made" folder.

/// <summary>Everything one removal took away, so Undo can put it all back exactly.</summary>
public sealed class RemovalRecord
{
    internal List<RemovedEntry> Items { get; } = [];

    /// <summary>The wallpapers that were taken off the list.</summary>
    public IReadOnlyList<LibraryEntry> Entries => Items.Select(i => i.Entry).ToList();
    public int Count => Items.Count;
    /// <summary>True if one of them was set as a wallpaper (so the wallpaper has to change).</summary>
    public bool WasInUse => Items.Any(i => i.WasActive || i.Screens.Count > 0);
}

/// <summary>One removed wallpaper: where it was in the list, and where it was being shown.</summary>
internal sealed record RemovedEntry(LibraryEntry Entry, int Index, bool WasActive, List<string> Screens, bool WasDay, bool WasNight);

/// <summary>What happened when DriftWall tried to delete its own copies.</summary>
public sealed record DeleteResult(int Deleted, long BytesFreed, List<string> Refused, List<string> Failed);

public static class LibraryLogic
{
    // ---------------- Removing and undo ----------------

    /// <summary>
    /// Takes these wallpapers off the list. The files themselves are never touched.
    /// Also forgets them as the wallpaper, a screen's wallpaper, or the day/night wallpaper.
    /// </summary>
    public static RemovalRecord Remove(AppSettings settings, IEnumerable<LibraryEntry> entries)
    {
        var record = new RemovalRecord();
        // Note where each one was first, so Undo can put them back in the same order.
        var targets = entries.Distinct()
            .Select(e => (Entry: e, Index: settings.Library.IndexOf(e)))
            .Where(t => t.Index >= 0)
            .OrderBy(t => t.Index)
            .ToList();

        foreach (var (entry, index) in targets)
        {
            bool active = Same(settings.ActivePath, entry.Path);
            var screens = settings.ScreenPaths.Where(p => Same(p.Value, entry.Path)).Select(p => p.Key).ToList();
            bool day = Same(settings.DayPath, entry.Path), night = Same(settings.NightPath, entry.Path);
            record.Items.Add(new RemovedEntry(entry, index, active, screens, day, night));

            if (active) settings.ActivePath = null;
            foreach (var screen in screens) settings.ScreenPaths.Remove(screen);
            if (day) settings.DayPath = null;
            if (night) settings.NightPath = null;
        }
        foreach (var (entry, _) in targets) settings.Library.Remove(entry); // only DriftWall's list changes
        return record;
    }

    /// <summary>Puts removed wallpapers back exactly where they were, with all their notes and screens.</summary>
    /// <returns>The wallpapers that went back on the list.</returns>
    public static List<LibraryEntry> Undo(AppSettings settings, RemovalRecord record)
    {
        var restored = new List<LibraryEntry>();
        // Going from the top of the list down puts each one back at its old spot.
        foreach (var item in record.Items.OrderBy(i => i.Index))
        {
            // Skip it if it is already back (for example, the same file was added again in the meantime).
            if (settings.Library.Contains(item.Entry) || settings.Find(item.Entry.Path) is not null) continue;
            settings.Library.Insert(Math.Min(item.Index, settings.Library.Count), item.Entry);
            if (item.WasActive) settings.ActivePath = item.Entry.Path;
            foreach (var screen in item.Screens) settings.ScreenPaths[screen] = item.Entry.Path;
            if (item.WasDay) settings.DayPath = item.Entry.Path;
            if (item.WasNight) settings.NightPath = item.Entry.Path;
            restored.Add(item.Entry);
        }
        return restored;
    }

    // ---------------- Missing files ----------------

    /// <summary>True when neither the file nor DriftWall's optimized copy of it can be found.</summary>
    public static bool IsMissing(LibraryEntry entry) => !File.Exists(entry.Path) && !File.Exists(entry.OptimizedPath);

    /// <summary>
    /// Writes down each file's size (so a moved file can be recognized later), and when each
    /// wallpaper was first seen missing (cleared again once it is found).
    /// </summary>
    /// <returns>True if anything changed and should be saved.</returns>
    public static bool UpdateMissingInfo(AppSettings settings, DateTime now)
    {
        bool changed = false;
        foreach (var entry in settings.Library)
        {
            var file = new FileInfo(entry.Path);
            if (file.Exists && (entry.FileSize != file.Length || entry.Fingerprint is null))
            {
                // New or changed file: write down its size and fingerprint. (Only then, because a fingerprint means reading a little of the file.)
                entry.FileSize = file.Length;
                entry.Fingerprint = Fingerprint(file.FullName) ?? entry.Fingerprint;
                changed = true;
            }

            bool missing = !file.Exists && !File.Exists(entry.OptimizedPath);
            if (missing && entry.MissingSince is null) { entry.MissingSince = now; changed = true; }
            if (!missing && entry.MissingSince is not null) { entry.MissingSince = null; changed = true; }
        }
        return changed;
    }

    /// <summary>The wallpapers that have been missing for more than <paramref name="days"/> days.</summary>
    public static List<LibraryEntry> MissingTooLong(AppSettings settings, DateTime now, int days) =>
        days <= 0 ? [] : settings.Library
            .Where(e => e.MissingSince is { } since && (now - since).TotalDays > days && IsMissing(e))
            .ToList();

    // ---------------- Finding moved files again ----------------

    /// <summary>
    /// If <paramref name="newFile"/> is a library file that went missing, returns that wallpaper.
    /// It must have the same file name, the same size AND the same fingerprint (the same bytes at its start and end).
    /// Two different clips that only share a name and size are not mixed up.
    /// </summary>
    public static LibraryEntry? FindMovedMatch(AppSettings settings, string newFile)
    {
        var file = new FileInfo(newFile);
        if (!file.Exists || settings.Find(newFile) is not null) return null;
        var candidates = settings.Library.Where(e =>
            e.FileSize is { } size && size == file.Length && e.Fingerprint is not null &&
            string.Equals(Path.GetFileName(e.Path), file.Name, StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(e.Path)).ToList();
        if (candidates.Count == 0) return null;
        var print = Fingerprint(file.FullName); // only read the file if the name and size already fit
        return print is null ? null : candidates.FirstOrDefault(e => e.Fingerprint == print);
    }

    /// <summary>
    /// A short code made from a file's size, its first 64 KB and its last 64 KB.
    /// Same file, same code. Reading only those parts keeps it quick, even for big videos.
    /// Returns null if the file can't be read.
    /// </summary>
    public static string? Fingerprint(string path)
    {
        const int Piece = 64 * 1024;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(stream.Length));
            var buffer = new byte[Piece];
            hash.AppendData(buffer, 0, stream.ReadAtLeast(buffer, Piece, throwOnEndOfStream: false));
            if (stream.Length > Piece)
            {
                stream.Seek(-Math.Min(Piece, stream.Length - Piece), SeekOrigin.End);
                hash.AppendData(buffer, 0, stream.ReadAtLeast(buffer, Piece, throwOnEndOfStream: false));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch { return null; }
    }

    /// <summary>
    /// Points a wallpaper at its file's new spot. Keeps the credit, license, source and screen choices.
    /// The heaviness label is cleared, because it may be a different file now.
    /// </summary>
    /// <param name="keepCopies">False if the new file may be different: then the old optimized copies no longer fit it.</param>
    public static void Relink(AppSettings settings, LibraryEntry entry, string newFile, bool keepCopies)
    {
        var oldPath = entry.Path;
        entry.Path = newFile;
        entry.FileSize = new FileInfo(newFile).Length;
        entry.Fingerprint = Fingerprint(newFile);
        entry.MissingSince = null;
        entry.Cost = null;
        entry.CostDetails = null;
        if (!keepCopies)
        {
            entry.OptimizedPath = null;
            entry.LitePath = null;
        }

        // Wherever the old spot was used, use the new one.
        if (Same(settings.ActivePath, oldPath)) settings.ActivePath = newFile;
        foreach (var screen in settings.ScreenPaths.Where(p => Same(p.Value, oldPath)).Select(p => p.Key).ToList())
            settings.ScreenPaths[screen] = newFile;
        if (Same(settings.DayPath, oldPath)) settings.DayPath = newFile;
        if (Same(settings.NightPath, oldPath)) settings.NightPath = newFile;
    }

    /// <summary>True if <paramref name="newFile"/> is surely the same file the wallpaper had before (same size and fingerprint).</summary>
    public static bool IsSameFile(LibraryEntry entry, string newFile)
    {
        var file = new FileInfo(newFile);
        return file.Exists && entry.FileSize == file.Length &&
               entry.Fingerprint is not null && entry.Fingerprint == Fingerprint(file.FullName);
    }

    // ---------------- Copies DriftWall made ----------------

    /// <summary>
    /// True only if <paramref name="path"/> is a full path to something INSIDE <paramref name="folder"/>.
    /// Tricks like "made\..\settings.json", a folder with a similar name ("made2"), or a half path are refused.
    /// </summary>
    public static bool IsInsideFolder(string? path, string? folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder)) return false;
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(folder)) return false;
        try
        {
            // GetFullPath works out every ".." first, so we compare where the path really goes.
            var full = Path.GetFullPath(path);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            return full.Length > root.Length && full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; } // a broken path is never "inside"
    }

    /// <summary>
    /// True if DriftWall may delete this file: it is inside the made folder, no wallpaper on the list uses it,
    /// and nothing on the way is a shortcut-like link (a junction or symbolic link) that could lead somewhere else.
    /// </summary>
    public static bool IsSafeToDelete(AppSettings settings, string path, string madeFolder)
    {
        if (!IsInsideFolder(path, madeFolder) || IsUsed(settings, path)) return false;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(madeFolder));
            var file = new FileInfo(Path.GetFullPath(path));
            if (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            for (var dir = file.Directory; dir is not null; dir = dir.Parent)
            {
                if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (string.Equals(Path.TrimEndingDirectorySeparator(dir.FullName), root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>True if any wallpaper on the list uses this file (as itself or as one of its copies).</summary>
    public static bool IsUsed(AppSettings settings, string path) =>
        settings.Library.Any(e => SameFile(e.Path, path) || SameFile(e.OptimizedPath, path) || SameFile(e.LitePath, path));

    /// <summary>
    /// The copies DriftWall made for these (already removed) wallpapers that nothing else uses any more.
    /// A loop made with "Fix the loop" lives in the made folder too, so it counts as well.
    /// </summary>
    public static List<string> CopiesOf(AppSettings settings, IEnumerable<LibraryEntry> removed, string madeFolder) =>
        removed.SelectMany(e => new[] { e.OptimizedPath, e.LitePath, e.Path })
            .OfType<string>()
            .Where(p => File.Exists(p) && IsSafeToDelete(settings, p, madeFolder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Every file in the made folder that no wallpaper on the list uses.</summary>
    public static List<string> UnusedCopies(AppSettings settings, string madeFolder)
    {
        if (!Directory.Exists(madeFolder)) return [];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // never follow links out of the folder
        };
        return Directory.EnumerateFiles(madeFolder, "*", options)
            .Where(p => IsSafeToDelete(settings, p, madeFolder))
            .ToList();
    }

    /// <summary>Deletes DriftWall's own copies. Anything not safe to delete (see IsSafeToDelete) is refused.</summary>
    public static DeleteResult DeleteCopies(AppSettings settings, IEnumerable<string> files, string madeFolder)
    {
        int deleted = 0;
        long bytes = 0;
        var refused = new List<string>();
        var failed = new List<string>();
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsSafeToDelete(settings, path, madeFolder)) { refused.Add(path); continue; }
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists) continue;
                long size = file.Length;
                file.Delete();
                deleted++;
                bytes += size;
            }
            catch { failed.Add(path); } // for example, it is playing right now
        }
        return new DeleteResult(deleted, bytes, refused, failed);
    }

    /// <summary>How big these files are together.</summary>
    public static long SizeOf(IEnumerable<string> files) =>
        files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });

    // ---------------- Little helpers ----------------

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameFile(string? a, string? b)
    {
        if (a is null || b is null) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return Same(a, b); }
    }
}
