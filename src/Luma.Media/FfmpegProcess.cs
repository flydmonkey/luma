using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Luma.Media;

internal static class FfmpegProcess
{
    public static async Task<(int ExitCode, string StandardError)> RunAsync(
        string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token = default,
        IProgress<double>? progress = null, TimeSpan expectedDuration = default, Stream? output = null)
    {
        token.ThrowIfCancellationRequested();
        if (progress is not null && output is not null)
            throw new ArgumentException("FFmpeg progress and binary output cannot share stdout.", nameof(output));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add("-nostdin");
        start.ArgumentList.Add("-nostats");
        start.ArgumentList.Add("-hide_banner");
        if (progress is not null)
        {
            start.ArgumentList.Add("-progress");
            start.ArgumentList.Add("pipe:1");
        }
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 FFmpeg。");
        // Closing the app may stop the thread pool before an async cancellation handler can run.
        // Kill the child on the cancelling thread, then let the usual async path drain the pipes.
        using var cancellation = deadline.Token.Register(static state => TryKill((Process)state!), process);
        // Even commands without an output stream report progress and diagnostics on stderr.
        // The deadline also covers waiting for the pipes to close.
        var stderr = DrainAsync(process.StandardError);
        var stdout = progress is null
            ? process.StandardOutput.BaseStream.CopyToAsync(output ?? Stream.Null)
            : ReadProgressAsync(process.StandardOutput, progress, expectedDuration);
        var finished = Task.WhenAll(process.WaitForExitAsync(), stdout, stderr);
        try
        {
            await finished.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return (process.ExitCode, await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { await finished.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { /* preserve the original cancellation or timeout */ }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"FFmpeg 处理超时（{timeout.TotalSeconds:0.##} 秒）。");
        }
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* already exited */ }
        catch (System.ComponentModel.Win32Exception) { /* may no longer be accessible */ }
        catch (AggregateException) { /* a descendant may have exited concurrently */ }
    }

    private static async Task ReadProgressAsync(StreamReader reader, IProgress<double> progress, TimeSpan duration)
    {
        const string prefix = "out_time_us=";
        double last = 0;
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (duration <= TimeSpan.Zero || !line.StartsWith(prefix, StringComparison.Ordinal)
                || !long.TryParse(line.AsSpan(prefix.Length), CultureInfo.InvariantCulture, out var microseconds))
            {
                continue;
            }

            // FFmpeg may report timestamps beyond the nominal length. Reserve 100% for the final rename.
            var fraction = Math.Min(0.99, microseconds / duration.TotalMicroseconds);
            if (fraction > last)
            {
                last = fraction;
                progress.Report(fraction);
            }
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        // A damaged recording can cause a diagnostic per packet. Retain only the tail.
        const int limit = 64 * 1024;
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > limit)
            {
                text.Remove(0, text.Length - limit);
            }
        }
        return text.ToString();
    }
}
