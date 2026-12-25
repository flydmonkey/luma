using System.Globalization;
using System.Text.RegularExpressions;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Luma.Media;

public sealed record AudioStreamInfo(string Codec, int SampleRate, int Channels, int Kbps);

public sealed record MediaDetails(TimeSpan Duration, int Width, int Height, double Fps, int Kbps,
    string VideoCodec, string Encoder, IReadOnlyList<AudioStreamInfo> Audio)
{
    public static async Task<MediaDetails> ReadAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var bytes = new FileInfo(path).Length;
        if (FfmpegLocator.Find() is { } ffmpeg)
        {
            try
            {
                // The diagnostic stream contains the input metadata even though no output is requested.
                var result = await FfmpegProcess.RunAsync(ffmpeg, ["-i", path],
                    TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
                var info = Parse(result.StandardError, bytes);
                if (info.Audio.Count > 0 || info.VideoCodec.Length > 0) return info;
            }
            catch (Exception ex) when (ex is TimeoutException or System.ComponentModel.Win32Exception or IOException)
            {
                // A local installation of FFmpeg is optional.
            }
        }

        return await ReadWithWindowsAsync(path, bytes, token).ConfigureAwait(false);
    }

    internal static async Task<MediaDetails?> TryReadWithWindowsAsync(string path, TimeSpan limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        try
        {
            return await ReadWithWindowsAsync(path, new FileInfo(path).Length, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Runtime.InteropServices.COMException
            or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<MediaDetails> ReadWithWindowsAsync(string path, long bytes, CancellationToken token)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(token).ConfigureAwait(false);
        using var source = MediaSource.CreateFromStorageFile(file);
        var item = new MediaPlaybackItem(source);
        await source.OpenAsync().AsTask(token).ConfigureAwait(false);
        var video = item.VideoTracks.FirstOrDefault()?.GetEncodingProperties();
        var audio = item.AudioTracks.Select(track => track.GetEncodingProperties())
            .Select(p => new AudioStreamInfo(p.Subtype, (int)p.SampleRate, (int)p.ChannelCount, (int)(p.Bitrate / 1000))).ToArray();
        var duration = source.Duration ?? TimeSpan.Zero;
        var rate = video?.FrameRate;
        var fps = rate is { Denominator: > 0 } ? (double)rate.Numerator / rate.Denominator : 0;
        return new MediaDetails(duration, (int)(video?.Width ?? 0), (int)(video?.Height ?? 0), fps,
            AverageKbps(bytes, duration), video?.Subtype ?? "", "", audio);
    }

    private static int AverageKbps(long bytes, TimeSpan duration) =>
        duration.TotalSeconds > 0 ? (int)Math.Round(bytes * 0.008 / duration.TotalSeconds) : 0;

    internal static MediaDetails Parse(string text, long bytes)
    {
        var audio = new List<AudioStreamInfo>();
        var duration = TimeSpan.Zero;
        var width = 0;
        var height = 0;
        var fps = 0d;
        var kbps = 0;
        var codec = "";
        var encoder = "";
        var inVideo = false;
        foreach (var item in text.Split('\n'))
        {
            var line = item.Trim();
            if (line.StartsWith("Duration:", StringComparison.Ordinal))
            {
                var time = Regex.Match(line, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
                if (time.Success)
                {
                    var seconds = Number(time.Groups[1].Value) * 3600d + Number(time.Groups[2].Value) * 60d +
                        double.Parse(time.Groups[3].Value, CultureInfo.InvariantCulture);
                    if (seconds < TimeSpan.MaxValue.TotalSeconds) duration = TimeSpan.FromSeconds(seconds);
                }
                kbps = Number(Regex.Match(line, @"bitrate:\s*(\d+) kb/s").Groups[1].Value);
            }
            if (line.StartsWith("Stream #", StringComparison.Ordinal))
            {
                inVideo = false;
                var stream = Regex.Match(line, @": (Video|Audio):\s*([^\s,]+)");
                if (!stream.Success) continue;
                var name = stream.Groups[2].Value.ToUpperInvariant();
                if (stream.Groups[1].Value == "Video")
                {
                    if (codec.Length > 0 || line.Contains("(attached pic)", StringComparison.Ordinal)) continue;
                    inVideo = true;
                    codec = name;
                    var size = Regex.Match(line, @"\b(\d{2,5})x(\d{2,5})\b");
                    width = Number(size.Groups[1].Value);
                    height = Number(size.Groups[2].Value);
                    double.TryParse(Regex.Match(line, @"(\d+(?:\.\d+)?) fps\b").Groups[1].Value,
                        CultureInfo.InvariantCulture, out fps);
                }
                else
                {
                    var sound = Regex.Match(line, @"(\d+) Hz,\s*([^,]+)");
                    var channels = sound.Groups[2].Value switch
                    {
                        "mono" => 1, "stereo" => 2,
                        var layout when layout.StartsWith("5.1") => 6,
                        var layout when layout.StartsWith("7.1") => 8,
                        var layout => Number(Regex.Match(layout, @"(\d+) channels").Groups[1].Value)
                    };
                    audio.Add(new AudioStreamInfo(name, Number(sound.Groups[1].Value), channels,
                        Number(Regex.Match(line, @"(\d+) kb/s").Groups[1].Value)));
                }
            }
            else if (inVideo && Regex.Match(line, @"(?i)^encoder\s*:\s*(.+)") is { Success: true } metadata)
            {
                encoder = metadata.Groups[1].Value;
            }
        }
        return new MediaDetails(duration, width, height, fps, kbps > 0 ? kbps : AverageKbps(bytes, duration),
            codec, encoder, audio);

        static int Number(string value) => int.TryParse(value, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
