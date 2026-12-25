using Luma.Core.Session;

namespace Luma.Obs;

public sealed record CompletedSegment(string Path, double DurationSeconds);

public sealed class HostStatus
{
    public CompletedSegment[]? CompletedSegments { get; set; }
    public bool Ok { get; set; }
    public int Phase { get; set; }
    public string EncoderName { get; set; } = "";
    public bool UsedHardware { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double EffectiveFps { get; set; }
    public long SkippedFrames { get; set; }
    public double EncodedDurationSeconds { get; set; }
    public bool NativeSegments { get; set; }
    public double SegmentDurationSeconds { get; set; }
    public string OutputPath { get; set; } = "";
    public string Error { get; set; } = "";
    public string Warning { get; set; } = "";
    public bool StopForced { get; set; }
    public bool OutputLost { get; set; }
    public string LostReason { get; set; } = "";
    public double SystemLevel { get; set; }
    public double MicLevel { get; set; }
    public bool SystemAudioAvailable { get; set; }
    public bool MicrophoneAvailable { get; set; }
    public bool CameraAvailable { get; set; }
    public bool TargetAvailable { get; set; }
    public bool BlackScreen { get; set; }
    public bool SustainedFrameDrops { get; set; }
    public bool AudioSilent { get; set; }

    public EngineStatus ToEngineStatus() => new()
    {
        Phase = (SessionPhase)Phase,
        OutputPath = OutputPath,
        EncoderName = EncoderName,
        UsedHardware = UsedHardware,
        Width = Width,
        Height = Height,
        EffectiveFps = EffectiveFps,
        SkippedFrames = SkippedFrames,
        BlackScreen = BlackScreen,
        SustainedFrameDrops = SustainedFrameDrops,
        AudioSilent = AudioSilent,
        EncodedDuration = TimeSpan.FromSeconds(Math.Max(0, EncodedDurationSeconds)),
        NativeSegments = NativeSegments,
        SegmentDuration = TimeSpan.FromSeconds(Math.Max(0, SegmentDurationSeconds)),
        SizeBytes = SegmentGate.FileSize(OutputPath),
        Warning = HostText.Localize(string.IsNullOrWhiteSpace(Warning)
            ? (string.IsNullOrWhiteSpace(Error) ? null : Error)
            : Warning) is { Length: > 0 } warning ? warning : null,
        StopForced = StopForced,
        OutputLost = OutputLost,
        LostReason = string.IsNullOrWhiteSpace(LostReason) ? null : LostReason,
        SystemLevel = Math.Clamp(SystemLevel, 0, 1),
        MicrophoneLevel = Math.Clamp(MicLevel, 0, 1),
        MicrophoneAvailable = MicrophoneAvailable
    };
}
