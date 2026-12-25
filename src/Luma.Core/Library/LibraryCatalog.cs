namespace Luma.Core.Library;

public sealed class LibraryCatalog
{
    private readonly Action<string, MediaFingerprint?> _recycle;
    public LibraryCatalog() => _recycle = RecycleBin.Move;
    internal LibraryCatalog(Action<string> recycle) => _recycle = (path, _) => recycle(path);

    public IReadOnlyList<LibraryItem> List(string saveFolder, CancellationToken token = default)
    {
        if (!Directory.Exists(saveFolder)) return [];
        var durations = LibraryFileInfo.ReadIndex(saveFolder);
        var pending = RecordingJournal.Pending(saveFolder);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<LibraryItem>();
        var posterDir = Path.Combine(LibraryPaths.MetaFolder(saveFolder), "posters");
        var posters = Directory.Exists(posterDir)
            ? Directory.EnumerateFiles(posterDir, "*.jpg").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        foreach (var info in new DirectoryInfo(saveFolder).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if (!IsMedia(info.Name)) continue;
            seen.Add(info.Name);
            if (ReadItem(info, durations, posters, pending) is { } item) items.Add(item);
        }

        foreach (var name in durations.Keys)
        {
            if (!seen.Contains(name) && IsMedia(name) && Path.GetFileName(name) == name)
                items.Add(Item(Path.Combine(saveFolder, name), name, 0, default, durations[name].Duration, missing: true));
        }
        return Sort(items);
    }

    public IReadOnlyList<LibraryItem> Update(string folder, IReadOnlyList<LibraryItem> existing,
        IReadOnlySet<string> changed, CancellationToken token = default)
    {
        if (!Directory.Exists(folder)) return [];
        var durations = LibraryFileInfo.ReadIndex(folder);
        var pending = RecordingJournal.Pending(folder);
        var items = existing.Where(item => !changed.Contains(item.Path)).ToList();
        foreach (var path in changed)
        {
            token.ThrowIfCancellationRequested();
            if (!IsMedia(path) || !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(folder),
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (ReadItem(new FileInfo(path), durations, null, pending) is { } item) items.Add(item);
        }
        return Sort(items);
    }

    private static LibraryItem[] Sort(IEnumerable<LibraryItem> items) => items
        .OrderByDescending(item => item.Created)
        .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static LibraryItem? ReadItem(FileInfo info, IReadOnlyDictionary<string, LibraryFileInfo.Entry> durations,
        HashSet<string>? posters, HashSet<string> pending)
    {
        try
        {
            durations.TryGetValue(info.Name, out var entry);
            if (!info.Exists)
                return entry is not null
                    ? Item(info.FullName, info.Name, 0, default, entry.Duration, missing: true) : null;
            var unfinished = pending.Contains(info.Name);
            if (IsBeingRecorded(info.FullName, unfinished)) return null;
            var poster = LibraryPaths.PosterFor(info.FullName);
            var stale = entry is not null && !entry.IsCurrent(info);
            var hasPoster = !stale && (posters?.Contains(poster) ?? File.Exists(poster))
                && (entry?.StalePosterTicks is not { } ticks || File.GetLastWriteTimeUtc(poster).Ticks != ticks);
            var duration = stale ? TimeSpan.Zero : entry?.Duration ?? TimeSpan.Zero;
            return Item(info.FullName, info.Name, info.Length, info.CreationTimeUtc, duration, missing: false,
                hasPoster ? poster : null,
                unfinished || (info.Name.EndsWith(".partial.mkv", StringComparison.OrdinalIgnoreCase) && duration == TimeSpan.Zero),
                LibraryFileStamp.From(info));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static string IdFor(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)))[..12];

    private static LibraryItem Item(string path, string fileName, long size, DateTimeOffset created,
        TimeSpan duration, bool missing, string? poster = null, bool needsReview = false, LibraryFileStamp? stamp = null)
    {
        return new LibraryItem
        {
            Id = IdFor(path),
            Path = path,
            Name = Path.GetFileNameWithoutExtension(fileName),
            SizeBytes = size,
            Duration = duration,
            Created = created,
            PosterPath = poster,
            Stamp = stamp,
            NeedsReview = needsReview,
            Missing = missing
        };
    }

    // Interrupted .partial.mkv files stay listed for repair; only one still held open by the recorder is hidden.
    private static bool IsBeingRecorded(string path, bool pending)
    {
        if (!pending && !path.EndsWith(".partial.mkv", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsMedia(string path)
        => Luma.Core.Settings.RecordingContainers.IsVideo(path)
            || path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".partial.mkv", StringComparison.OrdinalIgnoreCase);

    public void Delete(LibraryItem selected, MediaFingerprint? version)
    {
        if (!selected.Missing)
        {
            var current = new FileInfo(selected.Path);
            if (version is null || !current.Exists || selected.Stamp != LibraryFileStamp.From(current))
                throw new IOException(Localization.CoreText.F("job.changed", selected.Name));
        }
        DeleteCore(selected.Path, selected.Missing, version);
    }

    public void Delete(string path, bool missing = false) => DeleteCore(path, missing, null);

    private void DeleteCore(string path, bool missing, MediaFingerprint? version)
    {
        // File.Exists also returns false for access errors. Only a confirmed missing file
        // may bypass recycling, and only its index entry should be removed.
        try { _ = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (version is not null) throw new IOException(Localization.CoreText.F("job.changed", Path.GetFileName(path)), ex);
            RecordingBookmarks.Forget(path);
            LibraryOrganization.Forget(path);
            LibraryFileInfo.Forget(path);
            return;
        }
        if (missing) throw new IOException("The file has reappeared. Refresh the library before removing it.");
        version?.Verify(path);
        _recycle(path, version);
        if (File.Exists(path)) throw new IOException("Windows did not move the file to the Recycle Bin.");
        RecordingJournal.Complete(path);
        RecordingBookmarks.Forget(path);
        LibraryOrganization.Forget(path);
        LibraryFileInfo.Forget(path);

        try { File.Delete(LibraryPaths.PosterFor(path)); }
        catch (IOException) { /* A cached thumbnail may still be open. */ }
        catch (UnauthorizedAccessException) { }
    }

    public string Rename(string path, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName) || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("无效的文件名。", nameof(newName));
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(path);
        }

        var directory = System.IO.Path.GetDirectoryName(path) ?? throw new InvalidOperationException();
        var extension = System.IO.Path.GetExtension(path);
        var dest = System.IO.Path.Combine(directory, newName + extension);
        File.Move(path, dest);
        RecordingJournal.Move(path, dest);
        RecordingBookmarks.Move(path, dest);
        LibraryOrganization.Move(path, dest);
        LibraryFileInfo.Move(path, dest);
        var poster = FindPoster(path);
        if (poster is not null)
        {
            try { File.Move(poster, LibraryPaths.PosterFor(dest), overwrite: true); } catch (IOException) { }
        }
        return dest;
    }

    private static string? FindPoster(string path)
    {
        var poster = LibraryPaths.PosterFor(path);
        return File.Exists(poster) ? poster : null;
    }
}
