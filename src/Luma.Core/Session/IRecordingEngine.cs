using Luma.Core.Settings;

namespace Luma.Core.Session;

public enum SessionPhase
{
    Idle = 0,
    Countdown = 1,
    Recording = 2,
    Paused = 3,
    Processing = 4
}

public sealed class CaptureTarget
{
    public CaptureMode Mode { get; init; }
    public int MonitorIndex { get; init; }
    public string? WindowId { get; init; }
    public string? WindowTitle { get; init; }
    public int CropX { get; init; }
    public int CropY { get; init; }
    public int CropWidth { get; init; }
    public int CropHeight { get; init; }

    public bool IsReady => Mode switch
    {
        CaptureMode.Display => true,
        CaptureMode.AudioOnly => true,
        CaptureMode.Region => CropWidth > 0 && CropHeight > 0,
        CaptureMode.Window => !string.IsNullOrWhiteSpace(WindowId),
        CaptureMode.Game => false,
        _ => false
    };
}

public sealed record RecordingRequest
{
    public required string OutputPath { get; init; }
    public required CaptureTarget Target { get; init; }
    public required QualitySettings Quality { get; init; }
    public required bool CaptureSystemAudio { get; init; }
    public required bool CaptureMicrophone { get; init; }
    public bool MicrophoneMuted { get; init; }
    public RecordingRequest NextSegment(string outputPath, bool muted) =>
        this with { OutputPath = outputPath, MicrophoneMuted = CaptureMicrophone && muted };
    public int SegmentMinutes { get; init; }
    public int SegmentMaxMegabytes { get; init; }
    public string? MicrophoneDeviceId { get; init; }
    public double SystemVolume { get; init; } = 1;
    public double MicrophoneVolume { get; init; } = 1;
    public bool NoiseSuppression { get; init; }
    public bool ShowCursor { get; init; } = true;
    public DisplayCaptureMethod DisplayCapture { get; init; } = DisplayCaptureMethod.Auto;
    public OverlaySettings? Overlay { get; init; }
}

public sealed class EngineStatus
{
    public SessionPhase Phase { get; init; }
    /// <summary>Current file written by the engine, which may differ from the requested final path.</summary>
    public string OutputPath { get; init; } = "";
    public string EncoderName { get; init; } = "";
    public bool UsedHardware { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double EffectiveFps { get; init; }
    public long SkippedFrames { get; init; }
    public bool BlackScreen { get; init; }
    public bool SustainedFrameDrops { get; init; }
    public bool AudioSilent { get; init; }
    public TimeSpan EncodedDuration { get; init; }
    public bool NativeSegments { get; init; }
    public TimeSpan SegmentDuration { get; init; }
    public long? SizeBytes { get; init; }
    public TimeSpan FileDuration => NativeSegments ? SegmentDuration : EncodedDuration;
    public string? Warning { get; init; }
    public bool StopForced { get; init; }

    /// <summary>The output stopped by itself while recording, for example because the disk filled up.</summary>
    public bool OutputLost { get; init; }

    /// <summary>"disk", "encoder" or "other" when <see cref="OutputLost"/> is set.</summary>
    public string? LostReason { get; init; }

    /// <summary>Peak level from 0 (silence) to 1 (full scale) while recording.</summary>
    public double SystemLevel { get; init; }

    public double MicrophoneLevel { get; init; }
    public bool MicrophoneAvailable { get; init; }
}

public sealed class RecordingResult
{
    public bool Verified { get; init; } = true;
    public bool MovFallback { get; init; }
    public required string OutputPath { get; init; }
    public required TimeSpan Duration { get; init; }
    public required EngineStatus Status { get; init; }
}

public static class SessionStartRules
{
    public static string? Reject(CaptureTarget target)
    {
        if (target.Mode == CaptureMode.Game || IsGameMode(target.Mode.ToString()))
        {
            return Localization.CoreText.T("target.game");
        }

        return target.IsReady ? null : Localization.CoreText.T("target.none");
    }

    public static bool IsGameMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return false;
        }

        var text = mode.Trim();
        return text.Equals("game", StringComparison.OrdinalIgnoreCase)
            || text.Equals("3", StringComparison.Ordinal);
    }
}

public interface IRecordingEngine
{
    Task StartAsync(RecordingRequest request, CancellationToken token = default);
    Task PauseAsync();
    Task ResumeAsync();
    Task<RecordingResult> StopAsync();
    EngineStatus GetStatus();
}
