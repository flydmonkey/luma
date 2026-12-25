using System.Globalization;

namespace Luma.Media;

/// <summary>One seek and a single scaled JPEG, with no thumbnail files or long-running decode pass.</summary>
public static class TimelineThumbnails
{
    public static async Task<byte[]?> ReadAsync(string path, TimeSpan position, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (position < TimeSpan.Zero || path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
            || FfmpegLocator.Find() is not { } ffmpeg) return null;
        using var image = new JpegBuffer();
        try
        {
            var result = await FfmpegProcess.RunAsync(ffmpeg,
                ["-v", "error", "-threads", "1", "-ss", position.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                 "-i", path, "-map", "0:v:0", "-frames:v", "1", "-an", "-sn",
                 "-vf", "scale=192:108:force_original_aspect_ratio=decrease,pad=192:108:(ow-iw)/2:(oh-ih)/2,setsar=1",
                 "-c:v", "mjpeg", "-q:v", "5", "-threads", "1", "-f", "image2pipe", "pipe:1"],
                TimeSpan.FromSeconds(6), token, output: image).ConfigureAwait(false);
            return result.ExitCode == 0 ? image.Jpeg : null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return null; // the time scale and manual editing remain available
        }
    }

    // Drain any excess output so a malformed response cannot stall the process or grow the buffer.
    private sealed class JpegBuffer : MemoryStream
    {
        private const int Limit = 128 * 1024;
        private bool _overflow;
        public byte[]? Jpeg => !_overflow && Length >= 4 && GetBuffer()[0] == 0xff && GetBuffer()[1] == 0xd8
            ? ToArray() : null;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_overflow || Length + count > Limit) { _overflow = true; return; }
            base.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_overflow || Length + buffer.Length > Limit) _overflow = true;
            else base.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
