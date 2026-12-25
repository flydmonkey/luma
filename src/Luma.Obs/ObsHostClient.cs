using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Session;
using Luma.Core.Settings;
using Luma.Media;

namespace Luma.Obs;

public sealed partial class ObsHostClient : IRecordingEngine, IDisposable
{
    public const string PipeName = "luma-obs-host";
    public bool HasExited => _process is { HasExited: true };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private Process? _process;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private volatile EngineStatus _status = new();
    private string _outputPath = "";
    private TimeSpan _segmentOffset;
    private volatile SegmentFinalization _segments = new();
    public bool IsFinalizing(string path) => _segments.IsActive(path);
    private Task<RecordingResult>? _stopInFlight;
    private volatile bool _starting;

    public ObsHostClient() { }

    internal ObsHostClient(NamedPipeClientStream connected)
    {
        _pipe = connected;
        _reader = new StreamReader(connected, Encoding.UTF8, false, 4096, leaveOpen: true);
    }

    // A stale confirmation must never kill a replacement host or interrupt validation/remux.
    public Func<bool>? GetRecoveryAction()
    {
        lock (_gate)
        {
            if (_pipe is not { } pipe || (!_starting && _status.Phase == SessionPhase.Idle)) return null;
            return () =>
            {
                lock (_gate)
                {
                    if (pipe != _pipe || (!_starting && _status.Phase == SessionPhase.Idle)) return false;
                    ResetConnection();
                    _status = new EngineStatus();
                    return true;
                }
            };
        }
    }

    private static object BuildMessage(RecordingRequest request, bool preflight)
    {
        var overlay = request.Overlay;
        var marks = overlay?.Watermarks ?? [];
        var text = marks.FirstOrDefault(item => item.Kind == WatermarkKind.Text);
        var image = marks.FirstOrDefault(item => item.Kind == WatermarkKind.Image);
        var stamp = marks.FirstOrDefault(item => item.Kind == WatermarkKind.Timestamp);
        var mark = text ?? image ?? stamp;
        return new
        {
            op = preflight ? "preflight" : "start",
            extension = Path.GetExtension(request.OutputPath).ToLowerInvariant(),
            outputPath = preflight ? "" : request.OutputPath,
            segmentMinutes = request.SegmentMinutes,
            segmentMaxMegabytes = request.SegmentMaxMegabytes,
            posterPath = preflight ? "" : LibraryPaths.PreparePoster(request.OutputPath),
            mode = request.Target.Mode.ToString(),
            monitorIndex = request.Target.MonitorIndex,
            windowId = request.Target.WindowId ?? "",
            cropX = request.Target.CropX,
            cropY = request.Target.CropY,
            cropWidth = request.Target.CropWidth,
            cropHeight = request.Target.CropHeight,
            width = request.Quality.Resolution.Width,
            height = request.Quality.Resolution.Height,
            fps = request.Quality.FrameRate,
            bitrateKbps = request.Quality.BitrateKbps,
            quality = QualitySettings.QualityTarget(request.Quality.Level),
            hardware = request.Quality.HardwareEncoding,
            systemAudio = request.CaptureSystemAudio,
            microphone = request.CaptureMicrophone,
            micMuted = request.CaptureMicrophone && request.MicrophoneMuted,
            micId = Luma.Core.Session.AudioDeviceId.ToWasapi(request.MicrophoneDeviceId),
            systemVolume = request.SystemVolume,
            micVolume = request.MicrophoneVolume,
            noiseSuppression = request.NoiseSuppression,
            separateTracks = true,
            showCursor = request.ShowCursor,
            captureMethod = DisplayCaptureMethods.HostValue(request.DisplayCapture),
            camera = overlay?.CameraEnabled == true,
            cameraId = string.IsNullOrWhiteSpace(overlay?.CameraDeviceId) ? "default" : overlay!.CameraDeviceId,
            cameraName = overlay?.CameraDeviceName ?? "",
            cameraX = overlay?.CameraX ?? 0.5,
            cameraY = overlay?.CameraY ?? 0.5,
            cameraW = overlay?.CameraWidth ?? 0.24,
            cameraH = overlay?.CameraHeight ?? 0.24,
            textMark = text?.Content ?? "",
            textOpacity = text?.Opacity ?? 1,
            imagePath = image?.Content ?? "",
            imageOpacity = image?.Opacity ?? 0.9,
            timestamp = stamp is not null,
            markX = mark?.X ?? 0.02,
            markY = mark?.Y ?? 0.02,
            markW = mark?.Width ?? 0.2,
            markH = mark?.Height ?? 0.08
        };
    }

    public async Task<HostStatus> PreflightAsync(RecordingRequest request, CancellationToken token = default)
    {
        if (_status.Phase != SessionPhase.Idle || _stopInFlight is { IsCompleted: false })
            throw new InvalidOperationException(CoreText.T("session.busy"));
        _starting = true;
        try
        {
            await EnsureStartedAsync(token).ConfigureAwait(false);
            var probe = await SendAsync(BuildMessage(request, preflight: true), token, preflight: true).ConfigureAwait(false);
            ThrowIfFailed(probe, CoreText.T("op.start"));
            return probe;
        }
        catch
        {
            ResetConnection();
            throw;
        }
        finally { _starting = false; }
    }

    public async Task StartAsync(RecordingRequest request, CancellationToken token = default)
    {
        _starting = true;
        try
        {
            await EnsureStartedAsync(token).ConfigureAwait(false);
            var status = await SendAsync(BuildMessage(request, preflight: false), token, starting: true).ConfigureAwait(false);
            if (!status.Ok)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(status.Error) ? CoreText.T("op.start") : HostText.Localize(status.Error));
            }

        }
        catch
        {
            ResetConnection();
            throw;
        }
        finally { _starting = false; }
    }

    public async Task PauseAsync()
    {
        var status = await SendAsync(new { op = "pause" }).ConfigureAwait(false);
        ThrowIfFailed(status, CoreText.T("op.pause"));
    }

    public async Task ResumeAsync()
    {
        var status = await SendAsync(new { op = "resume" }).ConfigureAwait(false);
        ThrowIfFailed(status, CoreText.T("op.resume"));
    }

    public async Task MuteAsync(bool muted)
    {
        var status = await SendAsync(new { op = "mute", muted }).ConfigureAwait(false);
        ThrowIfFailed(status, CoreText.T("op.mute"));
    }

    public async Task SetVolumeAsync(double system, double microphone)
    {
        var status = await SendAsync(new { op = "volume", systemVolume = system, micVolume = microphone }).ConfigureAwait(false);
        ThrowIfFailed(status, CoreText.T("op.volume"));
    }

    public Task<RecordingResult> StopAsync()
    {
        lock (_gate)
        {
            if (_stopInFlight is { IsCompleted: false }) return _stopInFlight;
            return _stopInFlight = StopCoreAsync();
        }
    }

    private async Task<RecordingResult> StopCoreAsync()
    {
        try
        {
            var status = await SendAsync(new { op = "stop" }).ConfigureAwait(false);
            // The desktop releases its busy mask after 120 s. Keep the same
            // pipe request alive so a late reply still goes through validation.
            var elapsed = Stopwatch.StartNew();
            while ((SessionPhase)status.Phase == SessionPhase.Processing)
            {
                await Task.Delay(elapsed.Elapsed.TotalSeconds < 120 ? 200 : 1000).ConfigureAwait(false);
                status = await SendAsync(new { op = "status" }).ConfigureAwait(false);
            }

            if ((SessionPhase)status.Phase != SessionPhase.Idle)
            {
                ThrowIfFailed(status, CoreText.T("op.stop"));
                throw new InvalidOperationException(CoreText.T("op.stop"));
            }

            var path = string.IsNullOrWhiteSpace(status.OutputPath) ? _outputPath : status.OutputPath;
            var fileDuration = status.ToEngineStatus().FileDuration;
            var prior = await _segments.DrainAsync().ConfigureAwait(false);
            var completed = await RecordingFinalizer.FinalizeAsync(path, fileDuration).ConfigureAwait(false);
            if (completed is null)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(status.Error) ? CoreText.T("stop.invalid") : HostText.Localize(status.Error));
            }
            if (completed.Verified && !completed.MovFallback) RecordingJournal.Complete(path);
            path = completed.Path;

            var verified = completed.Verified && !prior.NeedsReview;
            var fallback = completed.MovFallback || prior.MovFallback;
            status.StopForced |= !status.Ok;
            status.Warning = string.Join(" ", new[]
            {
                status.StopForced ? (verified ? StopFileRules.ForcedWarning : null) : status.Warning,
                completed.Warning,
                prior.NeedsReview ? CoreText.T("stop.segmentReview") : null,
                prior.MovFallback && !completed.MovFallback ? CoreText.T("stop.movFallback") : null
            }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            status.Ok = verified;
            status.Error = "";

            status.OutputPath = path;
            _status = status.ToEngineStatus();
            return new RecordingResult
            {
                OutputPath = path,
                Verified = verified,
                MovFallback = fallback,
                Duration = fileDuration,
                Status = _status
            };
        }
        catch when (_process is null || _process.HasExited || _pipe is not { IsConnected: true })
        {
            _status = new EngineStatus();
            throw;
        }
    }

    public EngineStatus GetStatus() => _status;

    public async Task RefreshStatusAsync(CancellationToken token = default)
    {
        if (!await TryRefreshStatusAsync(token).ConfigureAwait(false) && _pipe is not { IsConnected: true })
        {
            throw new InvalidOperationException(CoreText.T("host.nostatus"));
        }
    }

    public async Task<bool> TryRefreshStatusAsync(CancellationToken token = default)
    {
        if (_pipe is not { IsConnected: true } || _process is { HasExited: true })
        {
            return false;
        }

        try
        {
            var status = await SendAsync(new { op = "status" }, token).ConfigureAwait(false);
            if (!status.Ok)
            {
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // A failed poll must leave the live recording connected.
            return false;
        }
    }

    public void Dispose() => ResetConnection();

    private void ObserveStatus(HostStatus status, bool starting)
    {
        var next = status.ToEngineStatus();
        if (starting && status.Ok)
        {
            _segments = new SegmentFinalization();
            _outputPath = next.OutputPath;
            _segmentOffset = TimeSpan.Zero;
            RecordingJournal.Begin(_outputPath);
        }
        else if (next.NativeSegments && next.OutputPath.Length > 0 &&
                 !string.Equals(_outputPath, next.OutputPath, StringComparison.OrdinalIgnoreCase))
        {
            var previous = _outputPath;
            var offset = next.EncodedDuration - next.SegmentDuration;
            var duration = offset - _segmentOffset;
            _segmentOffset = offset;
            _outputPath = next.OutputPath;
            RecordingJournal.Begin(_outputPath);
            // Hosts before 1.3.2 reported only a path change.
            if (status.CompletedSegments is null) _segments.Queue(previous, duration);
        }
        foreach (var closed in status.CompletedSegments ?? [])
        {
            if (!string.Equals(closed.Path, next.OutputPath, StringComparison.OrdinalIgnoreCase))
                _segments.Queue(closed.Path, TimeSpan.FromSeconds(Math.Max(0, closed.DurationSeconds)));
        }
        _status = next;
    }

    private static void ThrowIfFailed(HostStatus status, string fallback)
    {
        if (!status.Ok)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(status.Error) ? fallback : HostText.Localize(status.Error));
        }
    }
}
