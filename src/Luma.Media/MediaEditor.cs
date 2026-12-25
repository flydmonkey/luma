using System.Globalization;
using Luma.Core.Library;

namespace Luma.Media;

public sealed class MediaEditor
{
    // ffmpeg keeps one audio stream unless told otherwise; recordings can carry separate system and microphone tracks.
    private static readonly string[] AllStreams = ["-map", "0:v?", "-map", "0:a?"];

    public Task<string> CompressAsync(string input, bool replace = false, CancellationToken token = default,
        IProgress<double>? progress = null, MediaFingerprint? expectedSource = null) =>
        input.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
            ? RunAsync(input, replace, ["-i", input, "-map", "0:a", "-vn", "-c:a", "aac", "-b:a", "96k"],
                ".min.m4a", token, progress, expectedSource: expectedSource)
            : RunAsync(input, replace, ["-i", input, .. AllStreams, "-c:v", "libx264", "-crf", "28", "-c:a", "copy"],
                ".min.mp4", token, progress, expectedSource: expectedSource);

    public async Task<string> RepairAsync(string input, CancellationToken token = default, IProgress<double>? progress = null)
    {
        var result = await RunAsync(input, replace: false, ["-i", input, .. AllStreams, "-c", "copy"],
            ".fixed.mp4", token, progress).ConfigureAwait(false);
        Luma.Core.Library.RecordingJournal.Complete(input);
        return result;
    }

    public async Task<string> TrimAsync(string input, TimeSpan start, TimeSpan end, bool replace = false,
        CancellationToken token = default, IProgress<double>? progress = null, MediaFingerprint? expectedSource = null)
    {
        if (start < TimeSpan.Zero || end <= start)
        {
            throw new ArgumentException("结束时间必须晚于开始时间。");
        }

        token.ThrowIfCancellationRequested();
        expectedSource ??= MediaFingerprint.Capture(input);
        // Decoding after a seek discards samples preceding the in-point, unlike stream copying a GOP.
        var audio = input.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);
        string[] streams = audio ? ["-map", "0:a", "-vn"] :
            [.. AllStreams, "-c:v", "libx264", "-preset", "veryfast", "-crf", "18"];
        var result = await RunAsync(input, replace, [
            "-ss", Format(start), "-i", input, "-t", Format(end - start), .. streams,
            "-c:a", "aac", "-b:a", "160k"
        ], audio ? ".trim.m4a" : ".trim.mp4", token, progress,
            trimDuration: end - start, expectedSource: expectedSource).ConfigureAwait(false);
        try
        {
            var version = MediaFingerprint.Capture(result);
            var marks = RecordingBookmarks.Read(input, replace ? version : expectedSource);
            var clipped = TrimSelection.ClipBookmarks(marks, start, end);
            if (clipped.Length > 0 || replace && marks.Count > 0)
                RecordingBookmarks.Save(result, version, clipped);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning("Unable to transfer clip bookmarks: {0}", ex.Message);
        }
        return result;
    }

    public async Task<string> MergeAsync(IReadOnlyList<string> inputs, bool replace = false, CancellationToken token = default, IProgress<double>? progress = null)
    {
        if (inputs.Count < 2)
        {
            throw new ArgumentException("至少需要两个文件才能合并。");
        }

        var list = Path.Combine(Path.GetTempPath(), $"luma-concat-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllLinesAsync(list, inputs.Select(path => $"file '{path.Replace("'", "'\\''")}'"), token).ConfigureAwait(false);
            return await RunAsync(inputs[0], replace, ["-f", "concat", "-safe", "0", "-i", list, .. AllStreams, "-c", "copy"],
                ".merge.mp4", token, progress, mergeInputs: inputs).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(list); } catch { /* best-effort temporary-file cleanup */ }
        }
    }

    public Task<string> BurnSubtitlesAsync(string input, string subtitlePath, bool replace = false,
        CancellationToken token = default, IProgress<double>? progress = null)
    {
        var escaped = subtitlePath.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal);
        return RunAsync(input, replace, ["-i", input, .. AllStreams, "-vf", $"subtitles='{escaped}'", "-c:a", "copy"], ".sub.mp4", token, progress);
    }

    public async Task<string> BurnCaptionTextAsync(string input, string text, bool replace = false,
        CancellationToken token = default, IProgress<double>? progress = null)
    {
        var srt = Path.Combine(Path.GetTempPath(), $"luma-{Guid.NewGuid():N}.srt");
        var body = "1" + Environment.NewLine + "00:00:00,000 --> 00:00:03,000" + Environment.NewLine + text;
        try
        {
            await File.WriteAllTextAsync(srt, body, token).ConfigureAwait(false);
            return await BurnSubtitlesAsync(input, srt, replace, token, progress).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(srt); } catch { }
        }
    }

    public Task<string> MixMusicAsync(string input, string musicPath, double musicVolume, bool replace = false,
        CancellationToken token = default, IProgress<double>? progress = null) =>
        RunAsync(input, replace, [
            "-i", input, "-i", musicPath,
            "-filter_complex", FormattableString.Invariant($"[1:a]volume={musicVolume}[m];[0:a][m]amix=inputs=2:duration=first[a]"),
            "-map", "0:v", "-map", "[a]", "-c:v", "copy"
        ], ".music.mp4", token, progress);

    private static async Task<string> RunAsync(string input, bool replace, IReadOnlyList<string> args, string suffix,
        CancellationToken token, IProgress<double>? progress, TimeSpan? trimDuration = null, IReadOnlyList<string>? mergeInputs = null,
        MediaFingerprint? expectedSource = null)
    {
        token.ThrowIfCancellationRequested();
        if (replace) expectedSource ??= MediaFingerprint.Capture(input);
        expectedSource?.Verify(input);
        var ffmpeg = FfmpegLocator.Find() ?? throw new InvalidOperationException("未找到 FFmpeg。后期任务需要随包或 PATH 中的 ffmpeg.exe。");
        progress?.Report(0);
        var expected = TimeSpan.Zero;
        if (replace || (progress is not null && trimDuration is null))
        {
            foreach (var path in mergeInputs ?? [input])
            {
                var length = await MediaProbe.TryDurationAsync(path, ffmpeg, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                if (length <= TimeSpan.Zero)
                {
                    // An unknown source duration is acceptable for a separate export, never for replacement.
                    if (replace) throw new InvalidOperationException(Luma.Core.Localization.CoreText.T("stop.invalid"));
                    expected = TimeSpan.Zero;
                    break;
                }
                expected += length;
            }
        }
        expected = trimDuration ?? expected;

        var directory = Path.GetDirectoryName(input) ?? Directory.GetCurrentDirectory();
        var destination = replace ? input : Path.Combine(directory, Path.GetFileNameWithoutExtension(input) + suffix);
        using var output = new StagedMediaFile(destination);
        var result = await FfmpegProcess.RunAsync(ffmpeg, ["-n", .. args, output.TemporaryPath],
            TimeSpan.FromHours(24), token, progress, expected).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.StandardError) ? "FFmpeg 失败。" : result.StandardError);
        }

        var duration = await MediaProbe.TryDurationAsync(output.TemporaryPath, ffmpeg,
            TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        if (duration <= TimeSpan.Zero || (replace &&
            !Luma.Core.Session.StopFileRules.IsUsable(new FileInfo(output.TemporaryPath).Length, duration, expected)))
        {
            throw new InvalidOperationException(Luma.Core.Localization.CoreText.T("stop.invalid"));
        }

        token.ThrowIfCancellationRequested();
        if (!replace) expectedSource?.Verify(input);
        var published = output.Publish(replace, expectedSource);
        if (replace)
        {
            // The rename has committed. A locked cache must not turn a successful edit into a failed job.
            RecordingBookmarks.Published(input, published, false, expectedSource);
            LibraryOrganization.Published(input, published, false, expectedSource);
            // Remember updates an existing key in one write, without a window where the entry is missing.
            try { Luma.Core.Library.LibraryFileInfo.Remember(published, duration); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            try { File.Delete(Luma.Core.Library.LibraryPaths.PosterFor(published)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        progress?.Report(1);
        return published;
    }

    private static string Format(TimeSpan value) => value.TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture);
}
