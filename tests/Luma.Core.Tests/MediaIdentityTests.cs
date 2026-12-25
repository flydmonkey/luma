using Luma.Core.Library;
using Luma.Media;

namespace Luma.Core.Tests;

public sealed class MediaIdentityTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("luma-identity-");
    private string PathTo(string name) => Path.Combine(_directory.FullName, name);
    public void Dispose() => _directory.Delete(recursive: true);

    private (string Path, MediaFingerprint Fingerprint) Swap()
    {
        var path = PathTo("demo.mp4");
        File.WriteAllText(path, "first");
        var stamp = MediaFingerprint.Capture(path);
        File.Move(path, PathTo("moved.mp4"));
        File.WriteAllText(path, "other");
        File.SetLastWriteTimeUtc(path, new DateTime(stamp.LastWriteTicks, DateTimeKind.Utc));
        Assert.Equal(stamp.LastWriteTicks, MediaFingerprint.Capture(path).LastWriteTicks);
        return (path, stamp);
    }

    [Fact]
    public void A_refreshed_selection_is_lost_if_a_different_file_reuses_the_name_and_timestamps()
    {
        var path = PathTo("selected.mp4");
        File.WriteAllText(path, "first");
        var catalog = new LibraryCatalog(_ => throw new InvalidOperationException("Unexpected recycling"));
        var selected = Assert.Single(catalog.List(_directory.FullName));
        var version = MediaFingerprint.Capture(path);
        var guard = new RecycleBin.RecycleGuard(path, version);
        Assert.Equal(0, guard.PreDeleteItem(0x80, 0));
        Assert.True(Assert.Single(catalog.List(_directory.FullName)).SameVersionAs(selected, version));
        File.Move(path, PathTo("old.bin"));
        File.WriteAllText(path, "other");
        File.SetCreationTimeUtc(path, selected.Created.UtcDateTime);
        File.SetLastWriteTimeUtc(path, new DateTime(version.LastWriteTicks, DateTimeKind.Utc));
        var refreshed = Assert.Single(catalog.Update(_directory.FullName, [selected], new HashSet<string> { path }));
        Assert.False(refreshed.SameVersionAs(selected, version));
        Assert.Throws<IOException>(() => catalog.Delete(selected, version));
        Assert.True(guard.PreDeleteItem(0x80, 0) < 0);
        Assert.Equal("other", File.ReadAllText(path));
    }

    [Fact]
    public void A_confirmed_selection_must_match_its_listing_and_its_original_identity()
    {
        var path = PathTo("selected.mp4");
        var destination = PathTo("recycled.bin");
        File.WriteAllText(path, "first");
        var catalog = new LibraryCatalog(source => File.Move(source, destination));
        var selected = Assert.Single(catalog.List(_directory.FullName));
        Assert.Throws<IOException>(() => catalog.Delete(selected, null));
        File.AppendAllText(path, "more");
        var version = MediaFingerprint.Capture(path);
        var current = Assert.Single(catalog.List(_directory.FullName));
        Assert.False(current.SameVersionAs(selected));
        Assert.Throws<IOException>(() => catalog.Delete(selected, version));
        Assert.False(File.Exists(destination));
        catalog.Delete(current, version);
        Assert.Equal("firstmore", File.ReadAllText(destination));
    }

    [Fact]
    public async Task Queued_compression_denies_a_different_file_of_the_same_size_and_timestamp()
    {
        var (path, version) = Swap();
        await Assert.ThrowsAsync<IOException>(() => new MediaEditor().CompressAsync(path, replace: true, expectedSource: version));
        Assert.Equal("other", File.ReadAllText(path));
    }

    [Fact]
    public void Publish_denies_a_replacement_made_during_encoding()
    {
        var (path, version) = Swap();
        using var output = new StagedMediaFile(path);
        File.WriteAllText(output.TemporaryPath, "staged");
        Assert.Throws<IOException>(() => output.Publish(replace: true, version));
        Assert.Equal("other", File.ReadAllText(path));
    }

    [Fact]
    public void Publishing_an_unchanged_file_removes_its_backup()
    {
        var path = PathTo("demo.mp4");
        File.WriteAllText(path, "original");
        var version = MediaFingerprint.Capture(path);
        using var output = new StagedMediaFile(path);
        File.WriteAllText(output.TemporaryPath, "staged");
        Assert.Equal(path, output.Publish(replace: true, version));
        Assert.Equal("staged", File.ReadAllText(path));
        Assert.Empty(Directory.EnumerateFiles(LibraryPaths.MetaFolder(_directory.FullName)));
    }
}
