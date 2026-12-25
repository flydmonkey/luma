using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Luma.Core.Settings;

namespace Luma.Core.Lan;

internal sealed class LanStatusFeed
{
    private readonly SemaphoreSlim _streams = new(16);
    private readonly object _gate = new();
    private long _started;
    private Task<JsonElement>? _latest;

    // Concurrent browsers share one read of the desktop state, even when the UI is busy.
    private Task<JsonElement> Snapshot(Func<Task<JsonElement>> read)
    {
        lock (_gate)
        {
            if (_latest is null || (_latest.IsCompleted && Stopwatch.GetElapsedTime(_started).TotalMilliseconds >= 250))
            {
                _started = Stopwatch.GetTimestamp();
                _latest = read();
            }
            return _latest;
        }
    }

    public async Task WriteAsync(HttpListenerResponse response, LanAccess access, Func<bool> stillAllowed,
        Func<Task<JsonElement>> read, CancellationToken token)
    {
        if (!_streams.Wait(0))
        {
            response.StatusCode = 429;
            response.Close();
            return;
        }

        try
        {
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.SendChunked = true;
            string? previous = null;
            long lastWrite = 0;
            while (!token.IsCancellationRequested && stillAllowed())
            {
                var snapshot = await Snapshot(read).WaitAsync(token).ConfigureAwait(false);
                if (!stillAllowed()) break;
                var json = JsonSerializer.Serialize(LanAccessPolicy.SessionForClient(snapshot, access));
                if (previous != json || Stopwatch.GetElapsedTime(lastWrite).TotalSeconds >= 10)
                {
                    var message = previous == json ? ": keep-alive\n\n" : $"event: session\ndata: {json}\n\n";
                    await WriteFrameAsync(response, message, token).ConfigureAwait(false);
                    lastWrite = Stopwatch.GetTimestamp();
                    previous = json;
                }
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            if (!token.IsCancellationRequested)
            {
                await WriteFrameAsync(response, "event: access\ndata: {}\n\n", token).ConfigureAwait(false);
            }
            response.Close();
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException
                                   or OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            // A disconnect or host shutdown may occur in the middle of a chunk.
            response.Abort();
        }
        finally
        {
            _streams.Release();
        }
    }

    private static async Task WriteFrameAsync(HttpListenerResponse response, string frame, CancellationToken token)
    {
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(frame), token).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
    }
}
