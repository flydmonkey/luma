using System.Globalization;
using System.Text.RegularExpressions;

namespace Luma.Media;

public static class MediaProbe
{
    public static string Describe(string path) =>
        ReadProbeAsync(path, FfmpegLocator.Find(), TimeSpan.FromSeconds(8), default).GetAwaiter().GetResult() ?? "";

    public static TimeSpan TryDuration(string path) => TryDurationAsync(path).GetAwaiter().GetResult();

    public static Task<TimeSpan> TryDurationAsync(string path, CancellationToken token = default) =>
        TryDurationAsync(path, FfmpegLocator.Find(), TimeSpan.FromSeconds(5), token);

    internal static async Task<TimeSpan> TryDurationAsync(
        string path, string? ffmpeg, TimeSpan timeout, CancellationToken token)
    {
        if (ffmpeg is null)
        {
            var media = await MediaDetails.TryReadWithWindowsAsync(path, timeout, token).ConfigureAwait(false);
            return media?.Duration ?? TimeSpan.Zero;
        }
        var text = await ReadProbeAsync(path, ffmpeg, timeout, token).ConfigureAwait(false);
        if (text is null)
        {
            return TimeSpan.Zero;
        }

        var match = Regex.Match(text, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var hours) ||
            !int.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var minutes) ||
            !double.TryParse(match.Groups[3].Value, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.Zero;
        }

        var totalSeconds = hours * 3600d + minutes * 60d + seconds;
        return totalSeconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(totalSeconds) : TimeSpan.Zero;
    }

    private static async Task<string?> ReadProbeAsync(string path, string? ffmpeg, TimeSpan timeout, CancellationToken token)
    {
        if (ffmpeg is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            // ffmpeg -i intentionally has no output. It prints metadata and exits non-zero.
            var result = await FfmpegProcess.RunAsync(ffmpeg, ["-i", path], timeout, token).ConfigureAwait(false);
            return result.StandardError;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public static void TryPoster(string mediaPath)
    {
        if (!Luma.Core.Settings.RecordingContainers.IsVideo(mediaPath)
            || mediaPath.EndsWith(".partial.mkv", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!File.Exists(mediaPath))
        {
            return;
        }

        var poster = Luma.Core.Library.LibraryPaths.PreparePoster(mediaPath);
        if (File.Exists(poster) && new FileInfo(poster).Length > 0)
        {
            return;
        }

        var ffmpeg = FfmpegLocator.Find();
        if (ffmpeg is null)
        {
            try
            {
                ShellPoster(mediaPath, poster).GetAwaiter().GetResult();
            }
            catch
            {
                // poster is optional
            }
            return;
        }

        try
        {
            FfmpegProcess.RunAsync(ffmpeg,
                ["-y", "-ss", "0.4", "-i", mediaPath, "-frames:v", "1", "-vf", "scale=320:-1", poster],
                TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        }
        catch
        {
            // poster is optional
        }
    }

    private static async Task ShellPoster(string mediaPath, string poster)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(mediaPath);
        using var thumb = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 320);
        if (thumb is null || thumb.Type != Windows.Storage.FileProperties.ThumbnailType.Image)
        {
            return;
        }

        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(thumb);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Ignore);
        using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        output.Seek(0);
        await using var target = File.Create(poster);
        await output.AsStreamForRead().CopyToAsync(target);
    }
}
