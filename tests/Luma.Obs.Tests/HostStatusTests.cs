using Luma.Core.Session;

namespace Luma.Obs.Tests;

public sealed class HostStatusTests
{
    [Fact]
    public void Native_split_keeps_the_session_clock_and_validates_only_the_last_file()
    {
        var status = new HostStatus
        {
            Phase = (int)SessionPhase.Recording,
            NativeSegments = true,
            EncodedDurationSeconds = 630,
            SegmentDurationSeconds = 28
        }.ToEngineStatus();
        Assert.Equal(TimeSpan.FromSeconds(630), status.EncodedDuration);
        Assert.Equal(TimeSpan.FromSeconds(28), status.FileDuration);
        Assert.False(SegmentGate.Due(new Core.Settings.AutomationSettings { SegmentEnabled = true }, status));
    }

    [Fact]
    public void Segment_policy_receives_muxer_path_and_encoded_duration()
    {
        var host = new HostStatus
        {
            Phase = (int)SessionPhase.Recording,
            OutputPath = @"D:\Recordings\take.mov.partial.mkv",
            EncodedDurationSeconds = 12.5
        };

        var status = host.ToEngineStatus();
        Assert.Equal(host.OutputPath, status.OutputPath);
        Assert.Equal(TimeSpan.FromSeconds(12.5), status.EncodedDuration);
    }
}
