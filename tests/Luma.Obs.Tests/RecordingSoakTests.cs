using System.Diagnostics;
using System.Text.Json;
using Luma.Core.Library;
using Luma.Core.Session;
using Luma.Core.Settings;
using Luma.Media;
using Luma.Obs;
using Xunit.Abstractions;

namespace Luma.Obs.Tests;

public sealed class RecordingSoakTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "LongRunning")]
    [Trait("Category", "Soak")]
    public async Task Synthetic_recording_progresses_and_produces_a_playable_file()
    {
        var seconds = int.Parse(Environment.GetEnvironmentVariable("LUMA_SOAK_SECONDS") ?? "15");
        Assert.True(seconds is 15 or 7200 or 28800);
        var encoder = Environment.GetEnvironmentVariable("LUMA_SOAK_ENCODER") ?? "Software";
        var report = Environment.GetEnvironmentVariable("LUMA_SOAK_REPORT");
        var folder = Directory.CreateTempSubdirectory("Luma-soak-");
        var path = Path.Combine(folder.FullName, "test.mp4");
        void Log(object entry)
        {
            var json = JsonSerializer.Serialize(entry);
            output.WriteLine(json);
            if (report != null) File.AppendAllText(report, json + Environment.NewLine);
        }
        try
        {
            using var host = new ObsHostClient();
            var quality = QualitySettings.FromLevel(QualityLevel.Hd, 30);
            quality.HardwareEncoding = encoder != "Software";
            var request = new RecordingRequest
            {
                OutputPath = path, Target = new CaptureTarget { Mode = CaptureMode.AudioOnly },
                Quality = quality, CaptureSystemAudio = false, CaptureMicrophone = false
            };
            Log(new { started = DateTimeOffset.UtcNow, seconds, encoder, os = Environment.OSVersion.VersionString });
            await host.StartAsync(request);
            var clock = Stopwatch.StartNew();
            var length = TimeSpan.FromSeconds(seconds);
            var encoded = TimeSpan.Zero;
            while (clock.Elapsed < length)
            {
                var delay = Math.Min(15000, (length - clock.Elapsed).TotalMilliseconds);
                if (delay < 500) break;
                await Task.Delay(TimeSpan.FromMilliseconds(delay));
                await host.RefreshStatusAsync().WaitAsync(TimeSpan.FromSeconds(20));
                var state = host.GetStatus();
                Log(new { elapsed = clock.Elapsed.TotalSeconds, state.EncodedDuration, state.EncoderName,
                    state.UsedHardware, state.EffectiveFps, state.SkippedFrames, state.SizeBytes, state.OutputLost });
                Assert.False(state.OutputLost);
                Assert.True(state.EncodedDuration > encoded);
                Assert.True(DiskSpaceRules.FreeBytes(folder.FullName) > DiskSpaceRules.RefuseBelowBytes);
                encoded = state.EncodedDuration;
            }
            var result = await host.StopAsync().WaitAsync(TimeSpan.FromMinutes(4));
            var media = await MediaDetails.ReadAsync(path);
            Log(new { finished = DateTimeOffset.UtcNow, result.Verified, result.Status.EncoderName,
                media.Duration, media.VideoCodec, result.Status.StopForced });
            Assert.True(result.Verified, result.Status.Warning);
            Assert.False(result.Status.StopForced);
            Assert.NotEmpty(media.VideoCodec);
            Assert.InRange(Math.Abs((media.Duration - length).TotalSeconds), 0, 2);
            Assert.Empty(RecordingJournal.Pending(folder.FullName));
            Assert.Contains(result.Status.EncoderName, encoder switch
            {
                "AMD" => new[] { "h264_texture_amf" },
                "NVIDIA" => ["jim_nvenc", "ffmpeg_nvenc"],
                "Intel" => ["obs_qsv11_v2"],
                _ => ["obs_x264"]
            });
        }
        finally { folder.Delete(recursive: true); }
    }
}
