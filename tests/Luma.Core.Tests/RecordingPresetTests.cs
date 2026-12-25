using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Session;
using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class RecordingPresetTests
{
    [Fact]
    public void Apply_restores_a_snapshot_without_changing_devices_permissions_or_target()
    {
        var settings = new AppSettings
        {
            SaveFolder = @"C:\Private",
            LastMode = CaptureMode.Display,
            Quality = QualitySettings.FromLevel(QualityLevel.ExtraHd, 60),
            RecordingFormat = RecordingContainers.Mov,
            Lan = new LanSettings { Enabled = true, AccessKey = "local-secret" },
            ScreenAids = new ScreenAidSettings { ShowCursor = false },
            Audio = new AudioSettings
            {
                CaptureMicrophone = true,
                MicrophoneDeviceId = "private-device",
                SystemVolume = 145,
                MicrophoneVolume = 50,
                NoiseSuppression = false
            },
            Overlay = new OverlaySettings { CameraEnabled = true }
        };
        settings.Quality.HardwareEncoding = false;
        var preset = RecordingPreset.Capture("  Meeting  ", settings);
        settings.Quality.FrameRate = 10;
        settings.Audio.SystemVolume = 0;

        var target = new AppSettings
        {
            SaveFolder = @"C:\Other",
            LastMode = CaptureMode.Window,
            MonitorIndex = 3,
            Audio = new AudioSettings { CaptureSystem = false, MicrophoneDeviceId = "original" },
            ScreenAids = new ScreenAidSettings { HighlightClicks = true }
        };
        preset.ApplyTo(target);
        Assert.Equal("Meeting", preset.Name);
        Assert.Equal(QualityLevel.ExtraHd, target.Quality.Level);
        Assert.Equal(60, target.Quality.FrameRate);
        Assert.False(target.Quality.HardwareEncoding);
        Assert.Equal(RecordingContainers.Mov, target.RecordingFormat);
        Assert.Equal(145, target.Audio.SystemVolume);
        Assert.Equal(50, target.Audio.MicrophoneVolume);
        Assert.False(target.Audio.NoiseSuppression);
        Assert.False(target.ScreenAids.ShowCursor);
        Assert.True(target.ScreenAids.HighlightClicks);
        Assert.False(target.Audio.CaptureMicrophone);
        Assert.False(target.Audio.CaptureSystem);
        Assert.Equal("original", target.Audio.MicrophoneDeviceId);
        Assert.False(target.Overlay.CameraEnabled);
        Assert.False(target.Lan.Enabled);
        Assert.Equal(@"C:\Other", target.SaveFolder);
        Assert.Equal(CaptureMode.Window, target.LastMode);
        Assert.Equal(3, target.MonitorIndex);
        var json = JsonSerializer.Serialize(preset);
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local-secret", json);
        Assert.DoesNotContain("CameraEnabled", json);
        Assert.DoesNotContain("CaptureMicrophone", json);
    }

    [Fact]
    public void Save_and_delete_presets_stays_local_and_independent_of_general_settings()
    {
        var folder = Directory.CreateTempSubdirectory("luma-");
        try
        {
            var path = Path.Combine(folder.FullName, "settings.json");
            var store = new SettingsStore(path);
            var settings = new AppSettings { SaveFolder = folder.FullName };
            store.Save(settings);
            Assert.Empty(store.LoadPresets());
            var first = RecordingPreset.Capture("演示", settings);
            var second = RecordingPreset.Capture("Meeting", settings);
            store.SavePresets([first, second]);
            Assert.Equal([first, second], new SettingsStore(path).LoadPresets());
            Assert.DoesNotContain("Meeting", LanControlApi.SettingsForClient(store.Load()).ToJsonString());
            Assert.DoesNotContain("Meeting", File.ReadAllText(path));
            store.SavePresets([second]);
            Assert.Equal(second, Assert.Single(new SettingsStore(path).LoadPresets()));
            store.SavePresets([]);
            Assert.Empty(new SettingsStore(path).LoadPresets());
            Assert.Empty(folder.EnumerateFiles("*.tmp"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Invalid_names_and_out_of_range_values_are_handled()
    {
        var settings = new AppSettings();
        Assert.Throws<ArgumentException>(() => RecordingPreset.Capture(" ", settings));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingPreset.Capture(new string('x', RecordingPreset.MaxNameLength + 1), settings));
        new RecordingPreset
        {
            Name = "test", RecordingFormat = "bad", FrameRate = -15, Level = (QualityLevel)90,
            SystemVolume = 999, MicrophoneVolume = -1
        }.ApplyTo(settings);
        Assert.Equal(RecordingContainers.Mp4, settings.RecordingFormat);
        Assert.Equal(30, settings.Quality.FrameRate);
        Assert.Equal(QualityLevel.Hd, settings.Quality.Level);
        Assert.Equal(AudioSettings.MaxVolume, settings.Audio.SystemVolume);
        Assert.Equal(0, settings.Audio.MicrophoneVolume);
    }
}
