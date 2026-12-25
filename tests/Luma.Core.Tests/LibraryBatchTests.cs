using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class LibraryBatchTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("Luma-Batch-");
    private readonly LibraryCatalog _catalog = new();

    public void Dispose() => _folder.Delete(recursive: true);

    private string Write(string name, string data = "sample")
    {
        var path = Path.Combine(_folder.FullName, name);
        File.WriteAllText(path, data);
        return path;
    }

    private LibraryBatchSource Select(string path) =>
        new(_catalog.List(_folder.FullName).Single(item => item.Path == path), MediaFingerprint.Capture(path));

    [Fact]
    public void Rename_preview_preserves_cross_page_order_and_skipped_numbers()
    {
        for (var i = 0; i < LibraryPageSlice.PageSize + 3; ++i) Write($"take-{i:D3}.mp4");
        var selected = _catalog.List(_folder.FullName).OrderByDescending(item => item.Name)
            .Select(item => new LibraryBatchSource(item, MediaFingerprint.Capture(item.Path))).ToArray();
        var occupied = Write("demo-010.mp4", "protected");
        var plan = LibraryBatch.Plan(selected, LibraryBatchAction.Rename, path => path == selected[1].Item.Path,
            prefix: "demo-", first: 10);
        Assert.Equal(selected.Length, plan.Length);
        Assert.Equal(LibraryBatchIssue.Conflict, plan[0].Issue);
        Assert.Equal(LibraryBatchIssue.Busy, plan[1].Issue);
        Assert.Equal("demo-012.mp4", Path.GetFileName(plan[2].Destination));
        Assert.Equal($"demo-{plan.Length + 9:D3}.mp4", Path.GetFileName(plan[^1].Destination));
        Assert.Equal(selected[^1].Item.Path, plan[^1].Path);
        Assert.All(plan.Skip(2), item => Assert.True(item.Ready));
        Assert.Equal("protected", File.ReadAllText(occupied));
    }

    [Theory]
    [InlineData("../", 1)]
    [InlineData("CON.", 1)]
    [InlineData("bad:", 1)]
    [InlineData("test-", 0)]
    public void Invalid_prefix_or_number_does_not_create_a_destination(string prefix, int first)
    {
        var source = Select(Write("take.mp4"));
        var entry = Assert.Single(LibraryBatch.Plan([source], LibraryBatchAction.Rename, _ => false,
            prefix: prefix, first: first));
        Assert.Equal(LibraryBatchIssue.InvalidName, entry.Issue);
        Assert.Null(entry.Destination);
        Assert.True(File.Exists(source.Item.Path));
    }

    [Fact]
    public void Rename_preserves_mov_retry_suffix_and_moves_recording_metadata()
    {
        var path = Write("take.mov.partial.mkv");
        LibraryFileInfo.Remember(path, TimeSpan.FromSeconds(12));
        File.WriteAllText(LibraryPaths.PreparePoster(path), "poster");
        RecordingJournal.Begin(path);
        RecordingBookmarks.Save(path, MediaFingerprint.Capture(path), [new(TimeSpan.FromSeconds(2), "note")]);
        var entry = Assert.Single(LibraryBatch.Plan([Select(path)], LibraryBatchAction.Rename, _ => false,
            prefix: "clip-", first: 4));
        var target = LibraryBatch.Rename(_catalog, entry);
        Assert.Equal("clip-004.mov.partial.mkv", Path.GetFileName(target));
        Assert.False(File.Exists(path));
        Assert.Equal("poster", File.ReadAllText(LibraryPaths.PosterFor(target)));
        Assert.Equal(TimeSpan.FromSeconds(12), LibraryFileInfo.TryGet(target));
        Assert.Equal("note", Assert.Single(RecordingBookmarks.Read(target)).Title);
        Assert.Equal(Path.GetFileName(target), Assert.Single(RecordingJournal.Pending(_folder.FullName)));
    }

    [Fact]
    public async Task Changed_source_is_rejected_after_preview_for_every_operation()
    {
        var path = Write("take.mp4", "first");
        var selected = Select(path);
        var timestamp = File.GetLastWriteTimeUtc(path);
        var rename = Assert.Single(LibraryBatch.Plan([selected], LibraryBatchAction.Rename, _ => false, prefix: "clip-"));
        var export = Assert.Single(LibraryBatch.Plan([selected], LibraryBatchAction.Export, _ => false, _folder.FullName));
        var compress = Assert.Single(LibraryBatch.Plan([selected], LibraryBatchAction.Compress, _ => false));
        File.Move(path, path + ".old");
        Write("take.mp4", "other");
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.Throws<IOException>(() => LibraryBatch.Rename(_catalog, rename));
        await Assert.ThrowsAsync<IOException>(() => LibraryBatch.ExportAsync(export, CancellationToken.None));
        Assert.Throws<IOException>(() => LibraryBatch.Verify(compress));
        Assert.Equal("other", File.ReadAllText(path));
        Assert.False(File.Exists(rename.Destination));
        Assert.False(File.Exists(export.Destination));
    }

    [Fact]
    public async Task Export_keeps_original_format_and_never_overwrites_even_after_confirmation()
    {
        var path = Write("take.m4a");
        var selected = Select(path);
        var folder = _folder.CreateSubdirectory("out");
        var existing = Path.Combine(folder.FullName, "take.m4a");
        File.WriteAllText(existing, "other");
        LibraryBatchEntry Plan() => Assert.Single(LibraryBatch.Plan([selected], LibraryBatchAction.Export,
            _ => false, folder.FullName));
        var exported = await LibraryBatch.ExportAsync(Plan(), CancellationToken.None);
        Assert.Equal("take (2).m4a", Path.GetFileName(exported));
        Assert.Equal("sample", File.ReadAllText(exported));
        Assert.Equal("other", File.ReadAllText(existing));
        var late = Plan();
        File.WriteAllText(late.Destination!, "late");
        await Assert.ThrowsAsync<IOException>(() => LibraryBatch.ExportAsync(late, CancellationToken.None));
        Assert.Equal("late", File.ReadAllText(late.Destination!));
        Assert.Empty(folder.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public async Task Cancellation_after_opening_output_preserves_source_and_removes_staging_file()
    {
        var source = Select(Write("take.flv"));
        var folder = _folder.CreateSubdirectory("out");
        var item = Assert.Single(LibraryBatch.Plan([source], LibraryBatchAction.Export, _ => false, folder.FullName));
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LibraryBatch.ExportAsync(item, cancellation.Token, new CancelOnProgress(cancellation)));
        Assert.Empty(folder.EnumerateFiles());
        Assert.Equal("sample", File.ReadAllText(source.Item.Path));
    }

    private sealed class CancelOnProgress(CancellationTokenSource cancellation) : IProgress<double>
    {
        public void Report(double value) => cancellation.Cancel();
    }
}
