using Luma.Core.Session;

namespace Luma.Core.Tests;

public sealed class RecordingChecksTests
{
    [Fact]
    public void Muting_a_segment_keeps_the_source_and_does_not_change_the_next_take()
    {
        var start = new RecordingRequest
        {
            Target = new CaptureTarget { Mode = CaptureMode.AudioOnly }, OutputPath = "first.m4a",
            Quality = new QualitySettings(), CaptureSystemAudio = false, CaptureMicrophone = true
        };
        var muted = start.NextSegment("second.m4a", true);
        Assert.True(muted.CaptureMicrophone);
        Assert.True(muted.MicrophoneMuted);
        Assert.False(RecordingChecks.HasAudibleInput(muted));
        Assert.True(RecordingChecks.HasAudibleInput(muted.NextSegment("third.m4a", false)));
        Assert.True(RecordingChecks.HasAudibleInput(start));
        Assert.False(start.MicrophoneMuted);
    }

    [Fact]
    public void Destination_check_cleans_up_the_write_probe_and_leaves_existing_files_alone()
    {
        var folder = Directory.CreateTempSubdirectory("luma-check-");
        try
        {
            var existing = Path.Combine(folder.FullName, "saved.mp4");
            File.WriteAllText(existing, "keep me");
            RecordingChecks.VerifyDestination(folder.FullName);
            Assert.Equal(existing, Assert.Single(Directory.GetFiles(folder.FullName)));
            Assert.ThrowsAny<IOException>(() => RecordingChecks.VerifyDestination(existing));
            Assert.Equal("keep me", File.ReadAllText(existing));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false, 1, 1, false)]
    [InlineData(true, true, 0, 0, false)]
    [InlineData(false, true, 1, 0, false)]
    [InlineData(true, false, 0.5, 0, true)]
    [InlineData(false, true, 0, 0.5, true)]
    public void Only_enabled_nonzero_inputs_count_for_audio_only(bool system, bool microphone, double a, double b, bool audible)
    {
        var request = new RecordingRequest
        {
            Target = new CaptureTarget { Mode = CaptureMode.AudioOnly }, OutputPath = "test.m4a",
            Quality = new QualitySettings(), CaptureSystemAudio = system, CaptureMicrophone = microphone,
            SystemVolume = a, MicrophoneVolume = b
        };
        Assert.Equal(audible, RecordingChecks.HasAudibleInput(request));
    }

    [Fact]
    public void Sustained_warnings_only_fire_once_per_take_and_never_while_paused()
    {
        var warnings = new RecordingWarnings();
        Assert.Empty(warnings.Observe(new EngineStatus { Phase = SessionPhase.Paused, BlackScreen = true }));
        var live = new EngineStatus { Phase = SessionPhase.Recording, BlackScreen = true, SustainedFrameDrops = true };
        Assert.Equal([RecordingWarning.BlackScreen, RecordingWarning.DroppedFrames], warnings.Observe(live));
        Assert.Empty(warnings.Observe(live));
        Assert.Equal(RecordingWarning.Silence, Assert.Single(warnings.Observe(new EngineStatus
        {
            Phase = SessionPhase.Recording, BlackScreen = true, AudioSilent = true
        })));
        Assert.Equal(2, new RecordingWarnings().Observe(live).Count);
    }
}
