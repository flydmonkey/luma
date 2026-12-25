using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Luma.Core.Localization;
using Luma.Core.Session;

namespace Luma.Obs;

public sealed partial class ObsHostClient
{
    public async Task EnsureStartedAsync(CancellationToken token = default)
    {
        if (_pipe is { IsConnected: true } && _process is { HasExited: false })
        {
            return;
        }

        ResetConnection();
        var host = FindHost() ?? throw new InvalidOperationException(CoreText.T("host.missing"));
        var workDir = Path.GetDirectoryName(host) ?? AppContext.BaseDirectory;
        var instance = Guid.NewGuid().ToString("N");
        _process = Process.Start(new ProcessStartInfo
        {
            FileName = host,
            ArgumentList = { "--instance", instance },
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir
        }) ?? throw new InvalidOperationException(CoreText.T("host.start"));

        _pipe = new NamedPipeClientStream(".", PipeName + "-" + instance, PipeDirection.InOut, PipeOptions.Asynchronous);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (_process.HasExited)
            {
                throw new InvalidOperationException(CoreText.F("host.exited", _process.ExitCode));
            }

            try
            {
                await _pipe.ConnectAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                last = null;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        if (_pipe is not { IsConnected: true })
        {
            throw new InvalidOperationException(CoreText.F("host.connect", last?.Message ?? ""));
        }

        _reader = new StreamReader(_pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
    }

    private async Task<HostStatus> SendAsync(object message, CancellationToken token = default, bool starting = false, bool preflight = false)
    {
        await _send.WaitAsync(token).ConfigureAwait(false);
        try
        {
            NamedPipeClientStream pipe;
            StreamReader reader;
            lock (_gate)
            {
                if (_pipe is null || _reader is null)
                {
                    throw new InvalidOperationException(CoreText.T("host.disconnected"));
                }

                pipe = _pipe;
                reader = _reader;
            }

            var json = JsonSerializer.Serialize(message, JsonOptions) + "\n";
            var bytes = Encoding.UTF8.GetBytes(json);
            await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
            await pipe.FlushAsync(token).ConfigureAwait(false);
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false)
                       ?? throw new InvalidOperationException(CoreText.T("host.nostatus"));
            var status = JsonSerializer.Deserialize<HostStatus>(line, JsonOptions)
                         ?? throw new InvalidOperationException(CoreText.T("host.nostatus"));
            // Observe replies in wire order, including a split that happened during stop.
            lock (_gate)
            {
                if (_pipe != pipe) throw new InvalidOperationException(CoreText.T("host.disconnected"));
                if (!preflight && (status.Ok || (SessionPhase)status.Phase == SessionPhase.Idle))
                    ObserveStatus(status, starting);
            }
            return status;
        }
        finally
        {
            _send.Release();
        }
    }

    private void ResetConnection()
    {
        lock (_gate)
        {
            try { _reader?.Dispose(); } catch { /* ignore */ }
            try { _pipe?.Dispose(); } catch { /* ignore */ }
            _reader = null;
            _pipe = null;
            if (_process is { HasExited: false })
            {
                try { _process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            }

            _process?.Dispose();
            _process = null;
        }
    }


    public static string? FindHost()
    {
        return EnumerateHostCandidates()
            .Where(path => File.Exists(path) && File.Exists(Path.Combine(Path.GetDirectoryName(path) ?? "", "obs.dll")))
            .FirstOrDefault();
    }

    private static IEnumerable<string> EnumerateHostCandidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Luma.ObsHost.exe");
        yield return Path.Combine(AppContext.BaseDirectory, "obs-runtime", "Luma.ObsHost.exe");

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, ".obs-runtime", "Luma.ObsHost.exe");
            yield return Path.Combine(dir.FullName, "native", "Luma.ObsHost", "build", "bin", "Luma.ObsHost.exe");
        }
    }
}
