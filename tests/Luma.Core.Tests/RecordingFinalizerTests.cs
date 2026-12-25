using Luma.Core.Library;
using Luma.Media;

namespace Luma.Core.Tests;

public sealed class RecordingFinalizerTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-finalize-");
    private string FileInFolder(string name) => Path.Combine(_folder.FullName, name);
    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task Without_ffmpeg_nonempty_garbage_is_never_reported_as_a_verified_recording()
    {
        var source = FileInFolder("test.mov.partial.mkv");
        var destination = FileInFolder("test.mov");
        await File.WriteAllTextAsync(destination, "unrelated");
        Assert.Null(await RecordingFinalizer.CompleteAsync(source, TimeSpan.Zero, null, default));
        await File.WriteAllBytesAsync(source, []);
        Assert.Null(await RecordingFinalizer.CompleteAsync(source, TimeSpan.Zero, null, default));
        await File.WriteAllTextAsync(source, "original");
        var saved = await RecordingFinalizer.FinalizeAsync(source, TimeSpan.Zero, null, default);
        Assert.NotNull(saved);
        Assert.False(saved.Verified);
        Assert.True(saved.MovFallback);
        Assert.Contains("MKV", saved.Warning);
        Assert.Null(await RecordingFinalizer.CompleteAsync(source, TimeSpan.Zero, null, default));
        Assert.Equal("original", await File.ReadAllTextAsync(source));
        Assert.Equal("unrelated", await File.ReadAllTextAsync(destination));
    }

    [WithFfmpeg]
    public async Task Windows_can_verify_a_real_video_without_ffmpeg_and_detect_a_bad_duration()
    {
        var source = FileInFolder("video.mp4");
        await MakeRecordingAsync(source);
        var saved = await RecordingFinalizer.FinalizeAsync(source, TimeSpan.FromSeconds(1), null, default);
        Assert.True(saved?.Verified);
        Assert.True(await MediaProbe.TryDurationAsync(source, null, TimeSpan.FromSeconds(5), default) > TimeSpan.Zero);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaProbe.TryDurationAsync(source, null, TimeSpan.FromSeconds(5), new CancellationToken(canceled: true)));
        Assert.Null(await RecordingFinalizer.FinalizeAsync(source, TimeSpan.FromHours(1), null, default));
    }

    [WithFfmpeg]
    public async Task Mov_export_fallback_and_retry_preserve_the_source()
    {
        var source = FileInFolder("retry.mov.partial.mkv");
        await MakeRecordingAsync(source);
        var original = await File.ReadAllBytesAsync(source);
        var fallback = await RecordingFinalizer.FinalizeAsync(source, TimeSpan.FromSeconds(1), null, default);
        Assert.NotNull(fallback);
        Assert.True(fallback.MovFallback);
        Assert.Contains("MOV", fallback.Warning);
        RecordingJournal.Begin(source);
        var published = await RecordingFinalizer.RetryMovAsync(source);
        Assert.EndsWith(".mov", published);
        Assert.True(File.Exists(published));
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
        Assert.Empty(RecordingJournal.Pending(_folder.FullName));
    }

    [WithFfmpeg]
    public async Task Failed_mov_publish_returns_a_verified_mkv_and_an_explicit_warning()
    {
        var source = FileInFolder("blocked.mov.partial.mkv");
        await MakeRecordingAsync(source);
        Directory.CreateDirectory(FileInFolder("blocked.mov"));
        var result = await RecordingFinalizer.FinalizeAsync(source, TimeSpan.FromSeconds(1));
        Assert.NotNull(result);
        Assert.True(result.Verified);
        Assert.True(result.MovFallback);
        Assert.Equal(source, result.Path);
        Assert.Contains("MOV", result.Warning);
        Assert.True(File.Exists(source));
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Pure_aac_is_validated_without_rewriting_the_container()
    {
        var source = FileInFolder("pure.m4a");
        var generated = await FfmpegProcess.RunAsync(FfmpegLocator.Find()!,
            ["-f", "lavfi", "-i", "anullsrc=d=1", "-c:a", "aac", source], TimeSpan.FromSeconds(10));
        Assert.Equal(0, generated.ExitCode);
        var original = MediaFingerprint.Capture(source);
        var saved = await RecordingFinalizer.FinalizeAsync(source, TimeSpan.FromSeconds(1));
        Assert.True(saved?.Verified);
        Assert.Equal(original, MediaFingerprint.Capture(source));
    }

    [WithFfmpeg]
    public async Task Remux_validates_before_deleting_original_and_never_overwrites_existing_mov()
    {
        var source = FileInFolder("demo.mov.partial.mkv");
        var destination = FileInFolder("demo.mov");
        await MakeRecordingAsync(source);
        await File.WriteAllTextAsync(destination, "unrelated");
        var original = await File.ReadAllBytesAsync(source);

        Assert.Null(await RecordingFinalizer.CompleteAsync(source, TimeSpan.FromMinutes(5)));
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
        Assert.Equal("unrelated", await File.ReadAllTextAsync(destination));
        AssertNoStagedFiles();

        var output = await RecordingFinalizer.CompleteAsync(source, TimeSpan.FromSeconds(1));
        Assert.NotNull(output);
        Assert.EndsWith(".mov", output);
        Assert.NotEqual(destination, output);
        Assert.Equal("unrelated", await File.ReadAllTextAsync(destination));
        Assert.False(File.Exists(source));
        Assert.Contains("Video:", MediaProbe.Describe(output));
        Assert.Contains("Audio:", MediaProbe.Describe(output));
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Audio_only_preserves_original_until_checked_and_ignores_existing_sibling()
    {
        var source = FileInFolder("demo.m4a");
        var sibling = FileInFolder("demo.audio.m4a");
        await MakeRecordingAsync(source);
        var original = await File.ReadAllBytesAsync(source);
        await File.WriteAllTextAsync(sibling, "unrelated");

        Assert.Null(await RecordingFinalizer.CompleteAsync(source, TimeSpan.FromMinutes(5)));
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
        AssertNoStagedFiles();
        Assert.Equal(source, await RecordingFinalizer.CompleteAsync(source, TimeSpan.FromSeconds(1)));
        var info = MediaProbe.Describe(source);
        Assert.Contains("Audio:", info);
        Assert.DoesNotContain("Video:", info);
        Assert.Equal("unrelated", await File.ReadAllTextAsync(sibling));
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Failed_export_leaves_no_partial_file()
    {
        var source = FileInFolder("broken.mp4");
        await File.WriteAllTextAsync(source, "bad input");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MediaEditor().RepairAsync(source));
        Assert.Equal("bad input", await File.ReadAllTextAsync(source));
        Assert.Single(_folder.GetFiles());
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Concurrent_exports_publish_separate_files()
    {
        var source = FileInFolder("demo.mp4");
        await MakeRecordingAsync(source);
        var editor = new MediaEditor();
        var results = await Task.WhenAll(editor.RepairAsync(source), editor.RepairAsync(source));
        Assert.NotEqual(results[0], results[1]);
        Assert.All(results, path => Assert.True(File.Exists(path)));
        Assert.True(File.Exists(source));
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Replacing_a_stream_with_no_duration_is_refused_even_when_a_trim_would_be_possible()
    {
        var source = FileInFolder("stream.mkv");
        var generated = await FfmpegProcess.RunAsync(FfmpegLocator.Find()!,
            ["-f", "lavfi", "-i", "color=s=64x64:d=1", "-c:v", "libx264", "-f", "matroska", "-live", "1", source],
            TimeSpan.FromSeconds(15));
        Assert.True(generated.ExitCode == 0, generated.StandardError);
        Assert.Equal(TimeSpan.Zero, await MediaProbe.TryDurationAsync(source));
        var original = await File.ReadAllBytesAsync(source);
        var editor = new MediaEditor();

        await Assert.ThrowsAsync<InvalidOperationException>(() => editor.CompressAsync(source, replace: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            editor.TrimAsync(source, TimeSpan.Zero, TimeSpan.FromSeconds(0.5), replace: true));
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
        Assert.True(File.Exists(await editor.CompressAsync(source)));
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Replacing_a_file_updates_the_duration_and_removes_its_stale_poster()
    {
        var source = FileInFolder("demo.mp4");
        await MakeRecordingAsync(source);
        Luma.Core.Library.LibraryFileInfo.Remember(source, TimeSpan.FromMinutes(8));
        var poster = LibraryPaths.PreparePoster(source);
        await File.WriteAllTextAsync(poster, "stale");
        Assert.Equal(source, await new MediaEditor().CompressAsync(source, replace: true));
        Assert.Equal(await MediaProbe.TryDurationAsync(source), LibraryFileInfo.TryGet(source));
        Assert.False(File.Exists(poster));
    }

    [WithFfmpeg]
    public async Task Locked_cache_does_not_report_a_committed_replacement_as_a_failure()
    {
        var source = FileInFolder("demo.mp4");
        await MakeRecordingAsync(source);
        var poster = LibraryPaths.PreparePoster(source);
        using var lockedPoster = File.Create(poster);
        using var lockedIndex = File.Create(LibraryPaths.IndexPath(_folder.FullName));
        Assert.Equal(source, await new MediaEditor().CompressAsync(source, replace: true));
        Assert.True(await MediaProbe.TryDurationAsync(source) > TimeSpan.Zero);
    }

    [WithFfmpeg]
    public async Task Progress_is_monotonic_and_completes_only_after_publish()
    {
        var source = FileInFolder("demo.mp4");
        await MakeRecordingAsync(source);
        var progress = new ProgressLog();
        var published = await new MediaEditor().CompressAsync(source, progress: progress);
        Assert.True(File.Exists(published));
        Assert.Equal(0, progress.Values.First());
        Assert.Contains(progress.Values, value => value > 0 && value < 1);
        Assert.Equal(1, progress.Values.Last());
        Assert.Equal(progress.Values.OrderBy(value => value), progress.Values);
    }

    [WithFfmpeg]
    public async Task Cancelling_before_publish_prevents_completion_and_removes_staging_file()
    {
        var source = FileInFolder("demo.mp4");
        await MakeRecordingAsync(source);
        using var stop = new CancellationTokenSource();
        var progress = new ProgressLog(stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MediaEditor().CompressAsync(source, token: stop.Token, progress: progress));
        Assert.DoesNotContain(1d, progress.Values);
        Assert.True(File.Exists(source));
        Assert.Single(_folder.GetFiles());
        AssertNoStagedFiles();
    }

    [WithFfmpeg]
    public async Task Large_diagnostic_stream_does_not_block_output_or_exhaust_memory()
    {
        var result = await FfmpegProcess.RunAsync(FfmpegLocator.Find()!,
            ["-f", "lavfi", "-i", "color=s=64x64:d=20", "-vf", "showinfo", "-f", "rawvideo", "-"],
            TimeSpan.FromSeconds(15));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(65536, result.StandardError.Length);
    }

    [WithFfmpeg]
    public async Task Cancelling_a_running_writer_stops_the_process_and_releases_the_file()
    {
        var output = FileInFolder("cancel.mkv");
        using var stop = new CancellationTokenSource();
        var writing = FfmpegProcess.RunAsync(FfmpegLocator.Find()!,
            ["-re", "-f", "lavfi", "-i", "color=s=64x64:d=60", output], TimeSpan.FromSeconds(15), stop.Token);
        for (var i = 0; i < 100 && !File.Exists(output); i++) await Task.Delay(25);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(File.Exists(output));
        File.Delete(output);
    }

    [WithFfmpeg]
    public async Task Timeout_terminates_the_writer_and_releases_the_output()
    {
        var output = FileInFolder("timeout.mkv");
        await Assert.ThrowsAsync<TimeoutException>(() => FfmpegProcess.RunAsync(FfmpegLocator.Find()!,
            ["-re", "-f", "lavfi", "-i", "color=s=64x64:d=60", output], TimeSpan.FromMilliseconds(400)));
        File.Delete(output);
    }

    private static async Task MakeRecordingAsync(string path)
    {
        var result = await FfmpegProcess.RunAsync(FfmpegLocator.Find()!,
            ["-f", "lavfi", "-i", "color=s=64x64:d=1", "-f", "lavfi", "-i", "anullsrc=d=1",
             "-c:v", "libx264", "-c:a", "aac", "-f", path.EndsWith(".mkv") ? "matroska" : "mp4", path],
            TimeSpan.FromSeconds(15));
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    private void AssertNoStagedFiles()
    {
        var dir = LibraryPaths.MetaFolder(_folder.FullName);
        if (Directory.Exists(dir)) Assert.Empty(Directory.EnumerateFiles(dir));
    }

    private sealed class ProgressLog(CancellationTokenSource? stop = null) : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value)
        {
            Values.Add(value);
            if (value > 0) stop?.Cancel();
        }
    }

    private sealed class WithFfmpegAttribute : FactAttribute
    {
        public WithFfmpegAttribute()
        {
            if (FfmpegLocator.Find() is null)
            {
                Skip = "This test needs ffmpeg.";
            }
        }
    }
}
