using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class LibraryStorageTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-storage-");
    private readonly DuplicateScanner _scanner = new();

    private string Write(string name, byte[] data)
    {
        var path = Path.Combine(_folder.FullName, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private IReadOnlyList<LibraryItem> Items() => new LibraryCatalog().List(_folder.FullName);

    [Fact]
    public async Task Checks_entire_content_including_a_difference_beyond_the_shared_prefix()
    {
        var bytes = new byte[160_000];
        var original = Write("one.mp4", bytes);
        var duplicate = Write("copy.MP4", bytes);
        bytes[120_000] = 1;
        Write("other.mp4", bytes);
        var audio = Write("mic.m4a", [1, 2, 3]);
        Write("voice.m4a", [1, 2, 3]);
        Write("ignored.txt", [1, 2, 3]);
        var items = Items();
        var usage = LibraryUsage.Measure(items);
        Assert.Equal(5, usage.Count);
        Assert.Equal(480006, usage.Bytes);
        Assert.Equal("MP4", usage.Formats[0].Extension);
        Assert.Equal(3, usage.Formats[0].Count);
        var report = await _scanner.ScanAsync(items);
        Assert.Equal(2, report.Groups.Count);
        Assert.Equal(160003, report.ExtraBytes);
        Assert.Equal(2, report.Groups[0].Paths.Count);
        Assert.Contains(original, report.Groups[0].Paths);
        Assert.Contains(duplicate, report.Groups[0].Paths);
        Assert.Contains(audio, report.Groups[1].Paths);
        Assert.Equal(5, Items().Count);
    }

    [Fact]
    public async Task Replacing_a_different_file_at_the_same_path_invalidates_the_cached_match()
    {
        Write("one.mp4", [1, 2, 3]);
        var copy = Write("two.mp4", [1, 2, 3]);
        var time = File.GetLastWriteTimeUtc(copy);
        Assert.Single((await _scanner.ScanAsync(Items())).Groups);
        var changed = Write("new.tmp", [1, 4, 3]);
        File.SetLastWriteTimeUtc(changed, time);
        File.Move(changed, copy, overwrite: true);
        Assert.Empty((await _scanner.ScanAsync(Items())).Groups);
    }

    [Fact]
    public async Task Excludes_unfinished_empty_missing_and_unreadable_files_and_supports_cancel()
    {
        Write("empty.mp4", []);
        Write("empty2.mp4", []);
        Write("saved.mp4", [1, 2, 3]);
        var pending = Write("pending.mp4", [1, 2, 3]);
        RecordingJournal.Begin(pending);
        var missing = Write("missing.mp4", [1, 2, 3]);
        LibraryFileInfo.Remember(missing, TimeSpan.FromMinutes(2));
        File.Delete(missing);
        var occupied = Write("locked.mkv", [1, 2, 3]);
        var items = Items();
        Assert.Equal(5, LibraryUsage.Measure(items).Count);
        using var handle = File.Open(occupied, FileMode.Open, FileAccess.Read, FileShare.None);
        var report = await _scanner.ScanAsync(items);
        Assert.Empty(report.Groups);
        Assert.Equal(1, report.Skipped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _scanner.ScanAsync(items, new CancellationToken(true)));
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
