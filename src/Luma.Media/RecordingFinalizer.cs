using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Session;

namespace Luma.Media;

public sealed record FinalizedRecording(string Path, bool Verified, bool MovFallback)
{
    public string? Warning => (Verified, MovFallback) switch
    {
        (false, true) => CoreText.T("stop.unverified") + " " + CoreText.T("stop.movFallback"),
        (true, true) => CoreText.T("stop.movFallback"),
        (false, false) => CoreText.T("stop.unverified"),
        _ => null
    };
}

public static class RecordingFinalizer
{
    private const string PartialSuffix = ".partial.mkv";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConversionTimeout = TimeSpan.FromMinutes(2);

    public static bool CanRetryMov(string path) => path.EndsWith(".mov" + PartialSuffix, StringComparison.OrdinalIgnoreCase);

    // A retry is an export. Preserve the selected source even after a successful conversion.
    public static async Task<string> RetryMovAsync(string source, CancellationToken token = default)
    {
        if (!CanRetryMov(source)) throw new ArgumentException(CoreText.T("stop.invalid"), nameof(source));
        var result = await FinalizeAsync(source, TimeSpan.Zero, FfmpegLocator.Find(), token, keepOriginal: true).ConfigureAwait(false);
        if (result is not { Verified: true, MovFallback: false })
            throw new InvalidOperationException(CoreText.T("stop.movFallback"));
        RecordingJournal.Complete(source);
        return result.Path;
    }

    public static Task<string?> CompleteAsync(string source, TimeSpan duration, CancellationToken token = default) =>
        CompleteAsync(source, duration, FfmpegLocator.Find(), token);

    internal static async Task<string?> CompleteAsync(string source, TimeSpan duration, string? ffmpeg, CancellationToken token)
    {
        var outcome = await FinalizeAsync(source, duration, ffmpeg, token).ConfigureAwait(false);
        return outcome is { Verified: true } ? outcome.Path : null;
    }

    public static Task<FinalizedRecording?> FinalizeAsync(string source, TimeSpan duration, CancellationToken token = default) =>
        FinalizeAsync(source, duration, FfmpegLocator.Find(), token);

    // Null means known invalid. If the OS cannot verify a format, keep the recording for inspection.
    internal static async Task<FinalizedRecording?> FinalizeAsync(
        string source, TimeSpan duration, string? ffmpeg, CancellationToken token, bool keepOriginal = false)
    {
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(source);
        if (!file.Exists || file.Length == 0) return null;
        var remux = CanRetryMov(source);
        var audioOnly = source.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);
        if (ffmpeg is null)
        {
            var info = await MediaDetails.TryReadWithWindowsAsync(source, ProbeTimeout, token).ConfigureAwait(false);
            if (info is null || !HasExpectedTrack(info, audioOnly) || info.Duration <= TimeSpan.Zero)
                return new(source, false, remux);
            if (!StopFileRules.IsUsable(file.Length, info.Duration, duration)) return null;
            return new(source, !audioOnly || info.VideoCodec.Length == 0, remux);
        }

        var original = await ProbeAsync(source).ConfigureAwait(false);
        if (original is null) return null;
        // Direct AAC recordings need no second mux. Strip a video track only on legacy M4A captures.
        if (!remux && !(audioOnly && original.VideoCodec.Length > 0))
            return new(source, true, false);

        var destination = remux ? source[..^PartialSuffix.Length] : source;
        try
        {
            var expected = MediaFingerprint.Capture(source);
            using var output = new StagedMediaFile(destination);
            string[] arguments = remux
                ? ["-n", "-i", source, "-map", "0:v?", "-map", "0:a?", "-c", "copy", output.TemporaryPath]
                : ["-n", "-i", source, "-map", "0:a", "-vn", "-c:a", "copy", output.TemporaryPath];
            var result = await FfmpegProcess.RunAsync(ffmpeg, arguments, ConversionTimeout, token).ConfigureAwait(false);
            if (result.ExitCode == 0 && await ProbeAsync(output.TemporaryPath).ConfigureAwait(false) is { } converted
                && (!audioOnly || converted.VideoCodec.Length == 0) && converted.Audio.Count == original.Audio.Count)
            {
                token.ThrowIfCancellationRequested();
                expected.Verify(source);
                var published = output.Publish(replace: audioOnly, expected: expected);
                RecordingBookmarks.Published(source, published, keepOriginal, expected);
                LibraryOrganization.Published(source, published, keepOriginal, expected);
                if (remux && !keepOriginal)
                {
                    try
                    {
                        expected.Verify(source);
                        File.Delete(source);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return new(published, true, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            // Preserve the original. Never advertise the requested MOV when only the MKV was saved.
        }

        token.ThrowIfCancellationRequested();
        return new(source, remux, remux);

        async Task<MediaDetails?> ProbeAsync(string path)
        {
            var bytes = SegmentGate.FileSize(path);
            if (bytes == 0) return null;
            try
            {
                var result = await FfmpegProcess.RunAsync(ffmpeg, ["-i", path], ProbeTimeout, token).ConfigureAwait(false);
                var info = MediaDetails.Parse(result.StandardError, bytes);
                return HasExpectedTrack(info, audioOnly) && StopFileRules.IsUsable(bytes, info.Duration, duration) ? info : null;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }

    private static bool HasExpectedTrack(MediaDetails info, bool audioOnly) => audioOnly
        ? info.Audio.Count > 0
        : info.VideoCodec.Length > 0 && info.Width > 0 && info.Height > 0;
}
