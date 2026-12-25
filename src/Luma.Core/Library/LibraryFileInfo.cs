using System.Text.Json;

namespace Luma.Core.Library;

// This data is already returned by directory enumeration. Avoid a handle per item when listing a large library.
public readonly record struct LibraryFileStamp(long Bytes, long Written, long Created)
{
    public static LibraryFileStamp From(FileInfo info) =>
        new(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks);
}

public static class LibraryFileInfo
{
    internal sealed record Entry(double Seconds, LibraryFileStamp? Stamp, long? StalePosterTicks = null)
    {
        internal bool IsCurrent(FileInfo info) => Stamp is { } stamp && stamp == LibraryFileStamp.From(info);
        internal TimeSpan Duration => Seconds is > 0 && Seconds < TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(Seconds) : TimeSpan.Zero;
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string IndexPath(string saveFolder) => LibraryPaths.IndexPath(saveFolder);

    internal static void Absorb(string saveFolder, IReadOnlyDictionary<string, double> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        lock (Gate)
        {
            var map = Load(saveFolder);
            foreach (var (name, seconds) in entries)
            {
                if (name == Path.GetFileName(name)) map.TryAdd(name, CreateEntry(Path.Combine(saveFolder, name), seconds));
            }

            Save(saveFolder, map);
        }
    }

    public static TimeSpan? TryGet(string mediaPath)
    {
        var folder = Path.GetDirectoryName(mediaPath);
        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }

        var name = Path.GetFileName(mediaPath);
        var info = new FileInfo(mediaPath);
        return ReadIndex(folder).TryGetValue(name, out var entry) && entry.Duration > TimeSpan.Zero
            && (!info.Exists || entry.IsCurrent(info)) ? entry.Duration : null;
    }

    public static IReadOnlyDictionary<string, double> Read(string saveFolder)
    {
        return ReadIndex(saveFolder).Where(pair =>
        {
            var info = new FileInfo(Path.Combine(saveFolder, pair.Key));
            return !info.Exists || pair.Value.IsCurrent(info);
        }).ToDictionary(pair => pair.Key, pair => pair.Value.Seconds, StringComparer.OrdinalIgnoreCase);
    }

    internal static IReadOnlyDictionary<string, Entry> ReadIndex(string saveFolder)
    {
        LibraryPaths.MigrateLegacy(saveFolder);
        lock (Gate)
        {
            return Load(saveFolder);
        }
    }

    public static void Remember(string mediaPath, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        var folder = Path.GetDirectoryName(mediaPath);
        var name = Path.GetFileName(mediaPath);
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (Gate)
        {
            var map = Load(folder);
            map[name] = CreateEntry(mediaPath, duration.TotalSeconds, map.GetValueOrDefault(name));
            Save(folder, map);
        }
    }

    public static void RememberBatch(string folder, IReadOnlyDictionary<string, TimeSpan> durations,
        IReadOnlyDictionary<string, LibraryFileStamp>? probedVersions = null)
    {
        if (durations.Count == 0) return;
        lock (Gate)
        {
            var map = Load(folder);
            var changed = false;
            foreach (var (name, duration) in durations)
            {
                if (duration <= TimeSpan.Zero || name != Path.GetFileName(name)) continue;
                var path = Path.Combine(folder, name);
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                var current = LibraryFileStamp.From(info);
                if (probedVersions is not null && (!probedVersions.TryGetValue(name, out var expected)
                    || current != expected)) continue;

                // A recording may have finished or been renamed while a probe was in flight.
                if (map.TryGetValue(name, out var previous) && previous.Stamp == current && previous.Duration > TimeSpan.Zero) continue;
                map[name] = CreateEntry(path, duration.TotalSeconds, previous, current);
                changed = true;
            }
            if (changed) Save(folder, map);
        }
    }

    public static void Forget(string mediaPath)
    {
        var folder = Path.GetDirectoryName(mediaPath);
        var name = Path.GetFileName(mediaPath);
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (Gate)
        {
            var map = Load(folder);
            if (!map.Remove(name))
            {
                return;
            }

            Save(folder, map);
        }
    }

    public static void Move(string oldPath, string newPath)
    {
        var folder = Path.GetDirectoryName(oldPath);
        var oldName = Path.GetFileName(oldPath);
        var newName = Path.GetFileName(newPath);
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName))
        {
            return;
        }

        lock (Gate)
        {
            var map = Load(folder);
            if (!map.Remove(oldName, out var entry))
            {
                return;
            }

            map[newName] = entry;
            Save(folder, map);
        }
    }

    private static Entry CreateEntry(string path, double seconds, Entry? previous = null, LibraryFileStamp? stamp = null)
    {
        if (stamp is null && new FileInfo(path) is { Exists: true } info) stamp = LibraryFileStamp.From(info);
        if (previous is null || previous.Stamp == stamp) return new(seconds, stamp, previous?.StalePosterTicks);

        // A stale image might be open in the preview. Do not serve it even if the cache cannot be cleaned.
        var poster = new FileInfo(LibraryPaths.PosterFor(path));
        if (!poster.Exists) return new(seconds, stamp);
        var written = poster.LastWriteTimeUtc.Ticks;
        try { poster.Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(seconds, stamp, written); }
        return new(seconds, stamp);
    }

    private static Dictionary<string, Entry> Load(string saveFolder)
    {
        var path = IndexPath(saveFolder);
        var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return map;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return map;
            var upgrade = false;
            var written = File.GetLastWriteTimeUtc(path);
            foreach (var pair in document.RootElement.EnumerateObject())
            {
                if (pair.Name != Path.GetFileName(pair.Name) || pair.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    continue;
                if (pair.Value.ValueKind == JsonValueKind.Number && pair.Value.TryGetDouble(out var seconds))
                {
                    // Earlier builds only recorded seconds. Adopt the current file once, unless it changed after the index.
                    var info = new FileInfo(Path.Combine(saveFolder, pair.Name));
                    map[pair.Name] = new(seconds, info.Exists && info.LastWriteTimeUtc <= written
                        ? LibraryFileStamp.From(info) : null);
                    upgrade = true;
                }
                else if (pair.Value.ValueKind == JsonValueKind.Object && pair.Value.Deserialize<Entry>() is { } entry)
                    map[pair.Name] = entry;
            }
            if (upgrade)
            {
                try { Save(saveFolder, map); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (JsonException) { }
        return map;
    }

    private static void Save(string saveFolder, Dictionary<string, Entry> map)
    {
        LibraryPaths.EnsureMetaFolder(saveFolder);
        var path = IndexPath(saveFolder);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(map, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
