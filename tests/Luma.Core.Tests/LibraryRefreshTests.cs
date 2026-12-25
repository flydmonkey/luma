using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class LibraryRefreshTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("luma-library-").FullName;
    private readonly LibraryCatalog _catalog = new();
    private string Media(string name) => Path.Combine(_folder, name + ".mp4");

    [Fact]
    public void Same_name_replacement_invalidates_duration_and_poster_even_after_a_new_probe()
    {
        var media = Media("take");
        File.WriteAllText(media, "aaa");
        LibraryFileInfo.Remember(media, TimeSpan.FromSeconds(60));
        var poster = LibraryPaths.PreparePoster(media);
        File.WriteAllBytes(poster, [1]);
        var before = _catalog.List(_folder);
        Assert.Equal(poster, Assert.Single(before).PosterPath);
        var previous = LibraryFileStamp.From(new FileInfo(media));
        File.WriteAllText(media, "bbb");
        File.SetLastWriteTimeUtc(media, DateTime.UtcNow.AddMinutes(1));
        var rows = _catalog.Update(_folder, before, new HashSet<string> { media });
        Assert.Equal(TimeSpan.Zero, Assert.Single(rows).Duration);
        Assert.Null(rows[0].PosterPath);
        Assert.Null(Assert.Single(_catalog.List(_folder)).PosterPath);
        Assert.Null(LibraryFileInfo.TryGet(media));

        var duration = new Dictionary<string, TimeSpan> { ["take.mp4"] = TimeSpan.FromSeconds(7) };
        LibraryFileInfo.RememberBatch(_folder, duration, new Dictionary<string, LibraryFileStamp> { ["take.mp4"] = previous });
        Assert.Null(LibraryFileInfo.TryGet(media));
        using (File.Open(poster, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            LibraryFileInfo.RememberBatch(_folder, duration);
            Assert.Null(Assert.Single(_catalog.List(_folder)).PosterPath);
        }
        Assert.Equal(TimeSpan.FromSeconds(7), LibraryFileInfo.TryGet(media));
        Assert.Null(Assert.Single(_catalog.List(_folder)).PosterPath);
        File.SetLastWriteTimeUtc(poster, DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(poster, Assert.Single(_catalog.List(_folder)).PosterPath);
    }

    [Fact]
    public void Numeric_cache_migrates_once_and_can_detect_a_later_change_in_length()
    {
        var media = Media("take");
        File.WriteAllText(media, "short");
        LibraryPaths.EnsureMetaFolder(_folder);
        File.WriteAllText(LibraryFileInfo.IndexPath(_folder), "{\"take.mp4\":4}");
        Assert.Equal(TimeSpan.FromSeconds(4), LibraryFileInfo.TryGet(media));
        var written = File.GetLastWriteTimeUtc(media);
        File.WriteAllText(media, "longer");
        File.SetLastWriteTimeUtc(media, written);
        Assert.Null(LibraryFileInfo.TryGet(media));
        Assert.Empty(LibraryFileInfo.Read(_folder));
    }

    [Fact]
    public void A_batch_keeps_newer_recording_metadata_and_skips_removed_files()
    {
        File.WriteAllBytes(Media("a"), [1]);
        File.WriteAllBytes(Media("b"), [2]);
        LibraryFileInfo.Remember(Media("a"), TimeSpan.FromSeconds(30));
        LibraryFileInfo.RememberBatch(_folder, new Dictionary<string, TimeSpan>
        {
            ["a.mp4"] = TimeSpan.FromSeconds(1),
            ["b.mp4"] = TimeSpan.FromSeconds(2),
            ["gone.mp4"] = TimeSpan.FromSeconds(3)
        });
        Assert.Equal(TimeSpan.FromSeconds(30), LibraryFileInfo.TryGet(Media("a")));
        Assert.Equal(TimeSpan.FromSeconds(2), LibraryFileInfo.TryGet(Media("b")));
        Assert.Null(LibraryFileInfo.TryGet(Media("gone")));
        Assert.Empty(Directory.GetFiles(LibraryPaths.MetaFolder(_folder), "*.tmp"));
    }

    [Fact]
    public void Watcher_changes_match_a_full_scan_and_reuse_the_other_rows()
    {
        File.WriteAllBytes(Media("a"), [1]);
        File.WriteAllBytes(Media("b"), [2]);
        LibraryFileInfo.Remember(Media("b"), TimeSpan.FromSeconds(30));
        var before = _catalog.List(_folder);
        File.Delete(Media("b"));
        File.WriteAllBytes(Media("c"), [3]);
        var updated = _catalog.Update(_folder, before, new HashSet<string> { Media("b"), Media("c") });
        Assert.Same(before.Single(x => x.Name == "a"), updated.Single(x => x.Name == "a"));
        Assert.Equal(_catalog.List(_folder).Select(x => (x.Path, x.Missing, x.Duration)),
            updated.Select(x => (x.Path, x.Missing, x.Duration)));
    }

    [Fact]
    public void Only_interrupted_recordings_are_flagged_and_a_rename_keeps_the_marker()
    {
        var original = Media("a");
        RecordingJournal.Begin(original);
        using (var file = new FileStream(original, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            file.WriteByte(1);
            Assert.Empty(_catalog.List(_folder));
        }
        Assert.True(_catalog.List(_folder).Single().NeedsReview);
        var renamed = _catalog.Rename(original, "recovered");
        Assert.True(_catalog.List(_folder).Single().NeedsReview);
        RecordingJournal.Complete(renamed);
        Assert.False(_catalog.List(_folder).Single().NeedsReview);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(renamed));
    }

    [Fact]
    public void Search_dates_and_sorting_preserve_the_unfiltered_catalog()
    {
        File.WriteAllBytes(Media("Alpha"), [1]);
        File.WriteAllBytes(Media("Beta"), [2, 3]);
        File.SetCreationTime(Media("Alpha"), DateTime.Today.AddDays(-7));
        var all = _catalog.List(_folder);
        Assert.Equal("Alpha", Assert.Single(LibraryQuery.Apply(all, "ALP", null, LibrarySort.Name)).Name);
        var week = DateOnly.FromDateTime(DateTime.Today).AddDays(-6);
        Assert.Equal("Beta", Assert.Single(LibraryQuery.Apply(all, "", week, LibrarySort.Newest)).Name);
        Assert.Equal("Beta", LibraryQuery.Apply(all, "", null, LibrarySort.Largest)[0].Name);
        Assert.Same(all, LibraryQuery.Apply(all, "", null, LibrarySort.Newest));
    }

    [Fact]
    public void Old_folder_scan_observes_cancellation()
    {
        File.WriteAllBytes(Media("a"), [1]);
        Assert.Throws<OperationCanceledException>(() => _catalog.List(_folder, new CancellationToken(true)));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
