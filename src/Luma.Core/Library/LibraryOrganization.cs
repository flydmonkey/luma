using System.Text.Json;
using Luma.Core.Localization;

namespace Luma.Core.Library;

public enum TagEdit { Keep, Add, Remove, Replace }

/// <summary>Null leaves a field unchanged. An empty category or replacement tag list clears it.</summary>
public sealed record OrganizationEdit(bool? Favorite = null, string? Category = null,
    TagEdit TagMode = TagEdit.Keep, string? Tags = null);

public readonly record struct LibraryOrganizationFilter(bool FavoritesOnly, string? Category, string? Tag)
{
    public bool Matches(LibraryOrganization value) =>
        (!FavoritesOnly || value.Favorite) &&
        (Category is null || string.Equals(value.Category, Category, StringComparison.OrdinalIgnoreCase)) &&
        (Tag is null || (Tag.Length == 0 ? value.Tags.Count == 0 : value.Tags.Contains(Tag, StringComparer.OrdinalIgnoreCase)));
}

/// <summary>One per-folder index. Listing reuses the directory stamps. Edits verify selected file handles.</summary>
public sealed record LibraryOrganization(bool Favorite, string Category, IReadOnlyList<string> Tags)
{
    public static readonly LibraryOrganization Empty = new(false, "", []);
    private static readonly object Gate = new();
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Entry(LibraryFileStamp Stamp, MediaFingerprint Version, LibraryOrganization Value);

    public static string[] ParseTags(string? text) =>
        (text ?? "").Split(new[] { ',', '，', ';', '；', '\n' }, StringSplitOptions.TrimEntries)
            .Select(tag => tag.TrimStart('#', '＃').Trim()).Where(tag => tag.Length > 0).Distinct(Names).ToArray();

    public LibraryOrganization Edited(OrganizationEdit change) => Edited(change, ParseTags(change.Tags));

    private LibraryOrganization Edited(OrganizationEdit change, string[] tags)
    {
        IReadOnlyList<string> result = change.TagMode switch
        {
            TagEdit.Add => Tags.Union(tags, Names).ToArray(),
            TagEdit.Remove => Tags.Except(tags, Names).ToArray(),
            TagEdit.Replace => tags,
            _ => Tags
        };
        return new(change.Favorite ?? Favorite, change.Category?.Trim() ?? Category, result);
    }

    public static void Attach(string folder, IReadOnlyList<LibraryItem> items, IReadOnlySet<string>? changes = null,
        CancellationToken token = default)
    {
        Dictionary<string, Entry> map;
        try { lock (Gate) map = Read(folder); }
        catch (Exception ex) when (MetadataError(ex))
        {
            System.Diagnostics.Trace.TraceWarning("Library organization unavailable: {0}", ex.Message);
            return;
        }
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            // Incremental scans reuse unchanged rows which may already be attached to the UI.
            if (changes is not null && !changes.Contains(item.Path)) continue;
            item.Organization = !item.Missing && map.TryGetValue(Path.GetFileName(item.Path), out var entry)
                && entry.Stamp == item.Stamp ? entry.Value : Empty;
        }
    }

    public static void Update(string folder, IReadOnlyList<(LibraryItem Item, MediaFingerprint? Version)> selected,
        OrganizationEdit changes)
    {
        if (selected.Count == 0) return;
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var tags = ParseTags(changes.Tags);
        lock (Gate)
        {
            var map = Read(directory);
            foreach (var (item, version) in selected)
            {
                var info = new FileInfo(item.Path);
                if (item.Missing || version is null || !Names.Equals(directory, info.DirectoryName)
                    || !info.Exists || item.Stamp != LibraryFileStamp.From(info))
                    throw new IOException(CoreText.F("job.changed", item.Name));
                version.Verify(item.Path);
                var previous = map.TryGetValue(info.Name, out var entry) && entry.Version == version
                    ? entry.Value : Empty;
                var next = previous.Edited(changes, tags);
                if (!next.Favorite && next.Category.Length == 0 && next.Tags.Count == 0) map.Remove(info.Name);
                else map[info.Name] = new(LibraryFileStamp.From(info), version, next);
            }
            // Only commit after every selected file passed the identity check.
            Write(directory, map);
        }
    }

    public static void Move(string before, string after) => Transfer(before, after, false, null, rename: true);

    public static void Published(string source, string destination, bool keepOriginal, MediaFingerprint? expected = null)
        => Transfer(source, destination, keepOriginal, expected, rename: false);

    private static void Transfer(string source, string destination, bool keepOriginal, MediaFingerprint? expected, bool rename)
        => Maintain(() =>
        {
            var folder = Path.GetDirectoryName(source)!;
            var name = Path.GetFileName(source);
            var map = Read(folder);
            if (!map.TryGetValue(name, out var previous)) return;
            var file = new FileInfo(destination);
            var version = MediaFingerprint.Capture(file.FullName);
            var original = rename ? version : expected ?? MediaFingerprint.Capture(source);
            if (previous.Version != original) return;
            var sameFolder = Names.Equals(folder, file.DirectoryName);
            var updated = sameFolder ? map : Read(file.DirectoryName!);
            if (!keepOriginal) map.Remove(name);
            updated[file.Name] = new(LibraryFileStamp.From(file), version, previous.Value);
            Write(file.DirectoryName!, updated);
            if (!sameFolder && !keepOriginal) Write(folder, map);
        });

    public static void Forget(string path) => Maintain(() =>
    {
        var folder = Path.GetDirectoryName(path)!;
        var map = Read(folder);
        if (map.Remove(Path.GetFileName(path))) Write(folder, map);
    });

    private static bool MetadataError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException;

    private static void Maintain(Action operation)
    {
        try { lock (Gate) operation(); }
        catch (Exception ex) when (MetadataError(ex))
        {
            // Metadata maintenance never changes the success of a completed media operation.
            System.Diagnostics.Trace.TraceWarning("Library organization update failed: {0}", ex.Message);
        }
    }

    private static string Index(string folder) => Path.Combine(LibraryPaths.MetaFolder(folder), "organization.json");

    private static Dictionary<string, Entry> Read(string folder)
    {
        var path = Index(folder);
        if (!File.Exists(path)) return new(Names);
        var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path));
        if (entries is null || entries.Values.Any(entry => entry?.Version is null ||
            entry.Value?.Category is null || entry.Value.Tags is null || entry.Value.Tags.Any(tag => tag is null)))
            throw new JsonException("Invalid library organization index.");
        return new(entries, Names);
    }

    private static void Write(string folder, Dictionary<string, Entry> map)
    {
        var path = Index(folder);
        if (map.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        LibraryPaths.EnsureMetaFolder(folder);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(map));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
