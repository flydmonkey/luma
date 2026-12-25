using Luma.Core.Library;
using Luma.Media;

namespace Luma.Core.Tests;

public sealed class TrimTimelineTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-trim-test-");
    private string FilePath(string name) => Path.Combine(_folder.FullName, name);
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("00:00:01.234", 1234)]
    [InlineData("1:02.3", 62300)]
    [InlineData("62,45", 62450)]
    [InlineData("25:00:00.007", 90000007)]
    [InlineData("123", 123000)]
    public void Time_fields_accept_exact_milliseconds_and_do_not_wrap_at_midnight(string text, int milliseconds)
    {
        Assert.True(TrimSelection.TryParse(text, out var duration));
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), duration);
        Assert.True(TrimSelection.TryParse(TrimSelection.Format(duration), out var parsed));
        Assert.Equal(duration, parsed);
    }

    [Theory]
    [InlineData("00:60:00")]
    [InlineData("10:60")]
    [InlineData("-1")]
    [InlineData("1.2345")]
    [InlineData("1.1.1")]
    [InlineData("01::23")]
    [InlineData("NaN")]
    [InlineData("2147483647:01:00")]
    public void Invalid_times_are_rejected(string value) => Assert.False(TrimSelection.TryParse(value, out _));

    [Fact]
    public void Handles_cannot_cross_or_leave_the_recording()
    {
        var selection = new TrimSelection(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(4), selection.Drag(true, .4));
        Assert.Equal(TimeSpan.FromMilliseconds(4001), selection.Drag(false, .1));
        Assert.Equal(TimeSpan.FromMilliseconds(4000), selection.Drag(true, 1.2));
        Assert.False(selection.TrySet(TimeSpan.Zero, TimeSpan.FromSeconds(11)));
        Assert.False(selection.TrySet(TimeSpan.Zero, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(1), selection.Length);
        Assert.Equal(TimeSpan.Zero, selection.Drag(true, -1));
        Assert.Equal(selection.Duration, selection.Drag(false, 2));
    }

    [Fact]
    public async Task Trim_rejects_a_stale_preview_before_starting_the_encoder()
    {
        var input = FilePath("take.mp4");
        File.WriteAllText(input, "old");
        var version = MediaFingerprint.Capture(input);
        File.Move(input, FilePath("original.mp4"));
        File.WriteAllText(input, "new");
        await Assert.ThrowsAsync<IOException>(() => new MediaEditor().TrimAsync(input,
            TimeSpan.Zero, TimeSpan.FromSeconds(1), expectedSource: version));
        Assert.Equal("new", File.ReadAllText(input));
        Assert.False(File.Exists(FilePath("take.trim.mp4")));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TimelineThumbnails.ReadAsync(input, TimeSpan.Zero, cancelled.Token));
    }

    [WithFfmpeg]
    public async Task Non_keyframe_trim_retains_all_audio_and_rebases_only_bookmarks_inside_the_selection()
    {
        var input = FilePath("take.mp4");
        await Generate(["-f", "lavfi", "-i", "testsrc2=s=192x108:r=25:d=3",
            "-f", "lavfi", "-i", "anullsrc=d=3", "-map", "0:v", "-map", "1:a", "-map", "1:a",
            "-c:v", "libx264", "-g", "250", "-c:a", "aac", input]);
        var version = MediaFingerprint.Capture(input);
        var start = TimeSpan.FromMilliseconds(1230);
        var end = TimeSpan.FromMilliseconds(1930);
        RecordingBookmarks.Save(input, version,
            [new(TimeSpan.Zero), new(start, "In"), new(start + TimeSpan.FromMilliseconds(140), "Next"), new(end)]);
        var output = await new MediaEditor().TrimAsync(input, start, end, expectedSource: version);
        var details = await MediaDetails.ReadAsync(output);
        Assert.InRange(details.Duration.TotalMilliseconds, 635d, 765d);
        Assert.Equal(2, details.Audio.Count);
        Assert.Equal(192, details.Width);
        Assert.Equal(new[] { new RecordingBookmark(TimeSpan.Zero, "In"), new RecordingBookmark(TimeSpan.FromMilliseconds(140), "Next") },
            RecordingBookmarks.Read(output).ToArray());
        Assert.Equal(4, RecordingBookmarks.Read(input, version).Count);
    }

    [WithFfmpeg]
    public async Task Timeline_jpegs_are_bounded_and_captured_without_creating_images_on_disk()
    {
        var input = FilePath("timeline.mp4");
        await Generate(["-f", "lavfi", "-i", "testsrc2=s=160x90:r=25:d=2", "-c:v", "libx264", input]);
        var first = await TimelineThumbnails.ReadAsync(input, TimeSpan.FromMilliseconds(120), default);
        var last = await TimelineThumbnails.ReadAsync(input, TimeSpan.FromMilliseconds(1660), default);
        Assert.NotNull(first);
        Assert.NotNull(last);
        Assert.InRange(first.Length, 4, 128 * 1024);
        Assert.Equal(0xff, first[0]);
        Assert.Equal(0xd8, first[1]);
        Assert.False(first.SequenceEqual(last));
        Assert.Single(_folder.GetFiles());
    }

    [WithFfmpeg]
    public async Task Audio_clips_stay_audio_only_and_compression_preserves_the_original_or_its_metadata()
    {
        var input = FilePath("voice.m4a");
        await Generate(["-f", "lavfi", "-i", "anoisesrc=d=3:r=48000", "-c:a", "aac", "-b:a", "160k", input]);
        var version = MediaFingerprint.Capture(input);
        var editor = new MediaEditor();
        var clip = await editor.TrimAsync(input, TimeSpan.FromMilliseconds(110), TimeSpan.FromMilliseconds(910));
        Assert.Equal(FilePath("voice.trim.m4a"), clip);
        var details = await MediaDetails.ReadAsync(clip);
        Assert.Empty(details.VideoCodec);
        Assert.Single(details.Audio);
        Assert.InRange(details.Duration.TotalMilliseconds, 750d, 850d);
        Assert.Null(await TimelineThumbnails.ReadAsync(input, TimeSpan.Zero, default));

        var compressed = await editor.CompressAsync(input);
        Assert.Equal(FilePath("voice.min.m4a"), compressed);
        var audio = await MediaDetails.ReadAsync(compressed);
        Assert.Empty(audio.VideoCodec);
        Assert.Equal("AAC", Assert.Single(audio.Audio).Codec);
        Assert.InRange(audio.Kbps, 70, 120);
        version.Verify(input);
        var item = new LibraryCatalog().List(_folder.FullName).Single(i => i.Path == input);
        LibraryOrganization.Update(_folder.FullName, [(item, version)], new OrganizationEdit(Favorite: true));
        RecordingBookmarks.Save(input, version, [new(TimeSpan.FromSeconds(1), "test")]);
        Assert.Equal(input, await editor.CompressAsync(input, replace: true, expectedSource: version));
        Assert.Equal("test", Assert.Single(RecordingBookmarks.Read(input)).Title);
        var updated = new LibraryCatalog().List(_folder.FullName).Single(i => i.Path == input);
        LibraryOrganization.Attach(_folder.FullName, [updated]);
        Assert.True(updated.Organization.Favorite);
    }

    private static async Task Generate(string[] arguments)
    {
        var result = await FfmpegProcess.RunAsync(FfmpegLocator.Find()!, arguments, TimeSpan.FromSeconds(20));
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    private sealed class WithFfmpegAttribute : FactAttribute
    {
        public WithFfmpegAttribute()
        {
            if (FfmpegLocator.Find() is null) Skip = "This test needs ffmpeg.";
        }
    }
}
