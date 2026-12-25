using Luma.Core.Library;
using Luma.Core.Session;

namespace Luma.Core.Tests;

public sealed class RecordingBookmarkTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-marks-");
    public void Dispose() => _folder.Delete(true);

    private string Clip(string name)
    {
        var path = Path.Combine(_folder.FullName, name);
        File.WriteAllText(path, "clip");
        return path;
    }

    private static EngineStatus Live(string path, int seconds) => new()
    {
        Phase = SessionPhase.Recording, OutputPath = path, EncodedDuration = TimeSpan.FromSeconds(seconds)
    };

    [Fact]
    public async Task Paused_marks_deduplicate_and_native_segments_use_the_current_file_clock()
    {
        var first = Clip("part-1.mp4");
        var second = Clip("part-2.mp4");
        await RecordingBookmarks.AddAsync(Live(first, 37));
        File.AppendAllText(first, "more frames");
        var paused = new EngineStatus
        {
            Phase = SessionPhase.Paused, OutputPath = second, NativeSegments = true,
            EncodedDuration = TimeSpan.FromSeconds(70.25), SegmentDuration = TimeSpan.FromSeconds(10.25)
        };
        await Task.WhenAll(RecordingBookmarks.AddAsync(paused), RecordingBookmarks.AddAsync(paused));
        Assert.Equal("00:00:37.000", Assert.Single(RecordingBookmarks.Read(first)).Timecode);
        Assert.Equal("00:00:10.250", Assert.Single(RecordingBookmarks.Read(second)).Timecode);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RecordingBookmarks.AddAsync(new EngineStatus { OutputPath = second, Phase = SessionPhase.Idle }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mov_publication_carries_the_final_mark_and_retry_preserves_the_original(bool keepOriginal)
    {
        var input = Clip("take.mov.partial.mkv");
        var output = Clip("take.mov");
        var expected = MediaFingerprint.Capture(input);
        await RecordingBookmarks.AddAsync(Live(input, 3));
        var last = RecordingBookmarks.AddAsync(Live(input, 8));
        await Task.Run(() => RecordingBookmarks.Published(input, output, keepOriginal, expected));
        await last;
        Assert.Equal(2, RecordingBookmarks.Read(output).Count);
        Assert.Equal(keepOriginal ? 2 : 0, RecordingBookmarks.Read(input).Count);
    }

    [Fact]
    public async Task Preview_edits_survive_rename_and_stale_edits_cannot_label_a_replacement()
    {
        var path = Clip("clip.m4a");
        await RecordingBookmarks.AddAsync(Live(path, 1));
        var version = MediaFingerprint.Capture(path);
        var mark = Assert.Single(RecordingBookmarks.Read(path, version));
        RecordingBookmarks.Save(path, version, [mark with { Title = "  片头  " }]);
        var catalog = new LibraryCatalog(File.Delete);
        var moved = catalog.Rename(path, "renamed");
        Assert.Equal("片头", Assert.Single(RecordingBookmarks.Read(moved, version)).Title);
        File.Move(moved, moved + ".old");
        File.WriteAllText(moved, "new clip");
        Assert.Empty(RecordingBookmarks.Read(moved));
        Assert.Throws<IOException>(() => RecordingBookmarks.Save(moved, version, [mark]));
        await RecordingBookmarks.AddAsync(Live(moved, 2));
        RecordingBookmarks.Save(moved, MediaFingerprint.Capture(moved), []);
        Assert.Empty(RecordingBookmarks.Read(moved));
        await RecordingBookmarks.AddAsync(Live(moved, 6));
        catalog.Delete(moved);
        Assert.Empty(Directory.GetFiles(Path.Combine(LibraryPaths.MetaFolder(_folder.FullName), "bookmarks")));
    }

    [Fact]
    public async Task Replacing_an_audio_container_rebinds_marks_to_the_new_file_identity()
    {
        var path = Clip("sound.m4a");
        await RecordingBookmarks.AddAsync(Live(path, 2));
        var expected = MediaFingerprint.Capture(path);
        File.Move(Clip("replacement.m4a"), path, overwrite: true);
        RecordingBookmarks.Published(path, path, keepOriginal: false, expected);
        Assert.Single(RecordingBookmarks.Read(path));
    }
}
