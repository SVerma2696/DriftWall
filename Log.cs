using System.IO;

namespace DriftWall;

/// <summary>
/// A small diary of things that went wrong, so problems can be found later.
/// It is a plain text file, "driftwall.log", in DriftWall's folder. It never goes on the internet.
/// When it gets bigger than 1 MB, the old part is kept as "driftwall.old.log" and a new file starts.
/// </summary>
public static class Log
{
    private const long MaxSize = 1024 * 1024;
    private static readonly object Lock = new();

    /// <summary>
    /// Where the diary goes. Empty means "don't write anything" (used by the self-test and the tests,
    /// so they never touch your real files). The app sets it when it starts.
    /// </summary>
    public static string? Folder { get; set; }

    public static string? FilePath => Folder is null ? null : Path.Combine(Folder, "driftwall.log");

    /// <summary>Writes down that something went wrong, where, and why.</summary>
    public static void Error(string where, Exception error) => Write("ERROR", $"{where}: {error.GetType().Name}: {error.Message}");

    /// <summary>Writes down something worth knowing that is not an error.</summary>
    public static void Info(string message) => Write("INFO ", message);

    private static void Write(string kind, string message)
    {
        if (FilePath is not { } file) return;
        try
        {
            lock (Lock) // two threads writing at once would mix up their lines
            {
                Directory.CreateDirectory(Folder!);
                var info = new FileInfo(file);
                if (info.Exists && info.Length > MaxSize)
                    File.Move(file, Path.Combine(Folder!, "driftwall.old.log"), overwrite: true);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {kind} {message.ReplaceLineEndings(" | ")}{Environment.NewLine}");
            }
        }
        catch { /* if even the diary can't be written, there is nothing more we can do */ }
    }
}
