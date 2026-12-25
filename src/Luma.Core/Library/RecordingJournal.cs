namespace Luma.Core.Library;

/// <summary>Only unfinished recordings have a marker. A marker never authorizes changing the media itself.</summary>
public static class RecordingJournal
{
    private static string Folder(string directory) => Path.Combine(LibraryPaths.MetaFolder(directory), "unfinished");
    private static string Marker(string path) => Path.Combine(Folder(Path.GetDirectoryName(path)!), Path.GetFileName(path) + ".pending");

    public static void Begin(string path) => BestEffort(() =>
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var marker = Marker(path);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using var file = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write);
    });

    public static void Complete(string path) => BestEffort(() =>
    {
        if (!string.IsNullOrWhiteSpace(path)) File.Delete(Marker(path));
    });

    public static void Move(string before, string after) => BestEffort(() =>
    {
        var source = Marker(before);
        if (!File.Exists(source)) return;
        var target = Marker(after);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(source, target, true);
    });

    public static HashSet<string> Pending(string directory)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        BestEffort(() =>
        {
            if (!Directory.Exists(Folder(directory))) return;
            foreach (var marker in Directory.EnumerateFiles(Folder(directory), "*.pending"))
                names.Add(Path.GetFileNameWithoutExtension(marker));
        });
        return names;
    }

    private static void BestEffort(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A read-only metadata folder cannot be allowed to abort a live recording.
        }
    }
}
