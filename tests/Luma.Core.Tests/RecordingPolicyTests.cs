using Luma.Core.Localization;
using Luma.Core.Session;
using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class RecordingPolicyTests
{
    [Fact]
    public void Segment_duration_uses_only_encoded_time_and_waits_for_resume()
    {
        var settings = new AutomationSettings { SegmentEnabled = true, SegmentMinutes = 10 };
        EngineStatus At(SessionPhase phase, int seconds) =>
            new() { Phase = phase, EncodedDuration = TimeSpan.FromSeconds(seconds) };

        Assert.False(SegmentGate.Due(settings, At(SessionPhase.Paused, 600)));
        Assert.False(SegmentGate.Due(settings, At(SessionPhase.Recording, 599)));
        Assert.True(SegmentGate.Due(settings, At(SessionPhase.Recording, 600)));
        settings.SegmentEnabled = false;
        Assert.False(SegmentGate.Due(settings, At(SessionPhase.Recording, 601)));
    }

    [Fact]
    public void Mov_segment_size_uses_open_muxer_file_before_destination_exists()
    {
        var settings = new AutomationSettings { SegmentEnabled = true, SegmentMaxMegabytes = 1 };
        var destination = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mov");
        var status = new EngineStatus { Phase = SessionPhase.Recording, OutputPath = destination + ".partial.mkv" };
        Assert.False(SegmentGate.Due(settings, status));
        using var output = new FileStream(status.OutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        output.SetLength(1024 * 1024 - 1);
        Assert.False(SegmentGate.Due(settings, status));
        output.SetLength(1024 * 1024);
        Assert.False(File.Exists(destination));
        Assert.True(SegmentGate.Due(settings, status));
    }

    [Fact]
    public void Same_second_outputs_preserve_both_finished_and_recoverable_recordings()
    {
        var folder = Directory.CreateTempSubdirectory("luma-");
        try
        {
            var time = new DateTime(2026, 1, 2, 3, 4, 5);
            string Next() => RecordingFiles.NextOutputPath(folder.FullName, CaptureMode.Display, RecordingContainers.Mov, time);
            var first = Next();
            File.WriteAllText(first, "saved");
            var second = Next();
            Assert.NotEqual(first, second);
            File.WriteAllText(second + ".partial.mkv", "recoverable");

            var third = Next();
            Assert.NotEqual(first, third);
            Assert.NotEqual(second, third);
            Assert.EndsWith(".mov", third);
            Assert.EndsWith(".m4a", RecordingFiles.NextOutputPath(folder.FullName, CaptureMode.AudioOnly, RecordingContainers.Mov, time));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Ten_minute_segment_splits_and_keeps_the_first_file_playing()
    {
        Assert.False(SegmentGate.Due(true, TimeSpan.FromMinutes(9), 0, 10, 0));
        Assert.True(SegmentGate.Due(true, TimeSpan.FromMinutes(10), 0, 10, 0));
        Assert.True(SegmentGate.Due(true, TimeSpan.FromMinutes(1), 20L * 1024 * 1024, 0, 20));
        Assert.False(SegmentGate.Due(false, TimeSpan.FromMinutes(30), 0, 10, 0));
    }

    [Fact]
    public void Software_fallback_is_noticed_only_when_hardware_was_asked_for()
    {
        var software = new EngineStatus { Phase = SessionPhase.Recording, UsedHardware = false };
        var hardware = new EngineStatus { Phase = SessionPhase.Recording, UsedHardware = true };

        Assert.True(EncoderNotice.FellBackToSoftware(true, CaptureMode.Display, software));
        Assert.False(EncoderNotice.FellBackToSoftware(true, CaptureMode.Display, hardware));
        Assert.False(EncoderNotice.FellBackToSoftware(false, CaptureMode.Display, software));
        Assert.False(EncoderNotice.FellBackToSoftware(true, CaptureMode.AudioOnly, software));
        Assert.False(EncoderNotice.FellBackToSoftware(true, CaptureMode.Display, new EngineStatus { Phase = SessionPhase.Idle }));
    }

    [Fact]
    public void Silent_lan_start_hides_the_recording_bar()
    {
        Assert.False(RecordingChrome.ShowBar(enabled: true, fromLan: true, silentMode: true));
        Assert.True(RecordingChrome.ShowBar(enabled: true, fromLan: false, silentMode: true));
        Assert.True(RecordingChrome.ShowBar(enabled: true, fromLan: true, silentMode: false));
    }

    [Fact]
    public void Stopping_is_visible_and_a_forced_good_file_stays_usable()
    {
        Assert.Equal("stopping", StopFileRules.WireState(SessionPhase.Processing));
        Assert.Equal("recording", StopFileRules.WireState(SessionPhase.Recording));
        Assert.Equal("paused", StopFileRules.WireState(SessionPhase.Paused));
        Assert.Equal("idle", StopFileRules.WireState(SessionPhase.Idle));

        Assert.True(StopFileRules.IsUsable(4096, TimeSpan.FromSeconds(20), TimeSpan.Zero));
        Assert.True(StopFileRules.IsUsable(4096, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20.4)));
        Assert.False(StopFileRules.IsUsable(0, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20)));
        Assert.False(StopFileRules.IsUsable(4096, TimeSpan.Zero, TimeSpan.FromSeconds(20)));
        Assert.False(StopFileRules.IsUsable(4096, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20)));
        Assert.False(string.IsNullOrWhiteSpace(StopFileRules.ForcedWarning));
    }

    [Fact]
    public void Unsupported_system_language_falls_back_to_english()
    {
        Assert.Equal(UiLanguages.English, UiLanguages.ResolveEffective(UiLanguages.System, "fr-FR"));
        Assert.Equal(UiLanguages.English, UiLanguages.ResolveEffective(UiLanguages.System, "de-DE"));
        Assert.Equal(UiLanguages.SimplifiedChinese, UiLanguages.ResolveEffective(UiLanguages.System, "zh-CN"));
    }
}
