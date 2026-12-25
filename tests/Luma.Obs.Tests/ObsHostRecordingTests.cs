using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Library;
using Luma.Core.Session;
using Luma.Core.Settings;
using Luma.Media;
using Luma.Obs;

namespace Luma.Obs.Tests;

public sealed class ObsHostRecordingTests
{
    // Both inputs off feeds silence for M4A and a synthetic color source for the video containers.
    private static RecordingRequest SyntheticRequest(string path)
    {
        var quality = QualitySettings.FromLevel(QualityLevel.Sd, 10);
        quality.HardwareEncoding = false;
        return new RecordingRequest
        {
            OutputPath = path,
            Target = new CaptureTarget { Mode = CaptureMode.AudioOnly },
            Quality = quality,
            SegmentMinutes = 1,
            CaptureSystemAudio = false,
            CaptureMicrophone = false
        };
    }

    [Fact]
    [Trait("Category", "LongRunning")]
    [Trait("Category", "Synthetic")]
    public async Task Synthetic_mov_publishes_a_validated_file_and_a_later_interrupted_take_is_flagged()
    {
        var folder = Directory.CreateTempSubdirectory("luma-finalize-");
        try
        {
            var path = Path.Combine(folder.FullName, "first.mov");
            var next = Path.Combine(folder.FullName, "second.mp4");
            using (var host = new ObsHostClient())
            {
                var before = host.GetStatus();
                var probe = await host.PreflightAsync(SyntheticRequest(path));
                Assert.True(probe.Ok);
                Assert.Equal("obs_x264", probe.EncoderName);
                Assert.True(probe.TargetAvailable);
                Assert.True(probe.Width > 0 && probe.Height > 0);
                Assert.Same(before, host.GetStatus());
                Assert.Empty(folder.EnumerateFileSystemInfos());
                await host.StartAsync(SyntheticRequest(path));
                Assert.True(host.GetStatus().NativeSegments);
                Assert.Equal(path + ".partial.mkv", host.GetStatus().OutputPath);
                await Task.Delay(2500);
                var result = await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(120));
                Assert.Equal(path, result.OutputPath);
                Assert.Equal(path, host.GetStatus().OutputPath);
                Assert.Equal(new FileInfo(path).Length, result.Status.SizeBytes);
                Assert.True(MediaProbe.TryDuration(path) > TimeSpan.Zero);
                Assert.Empty(RecordingJournal.Pending(folder.FullName));
                await host.StartAsync(SyntheticRequest(next));
                await Task.Delay(4000);
            }
            // Dispose without StopAsync to simulate a lost host.
            var catalog = new LibraryCatalog();
            for (var i = 0; i < 40 && !catalog.List(folder.FullName).Any(item => item.NeedsReview); i++)
                await Task.Delay(100);
            Assert.Equal(next, Assert.Single(catalog.List(folder.FullName), item => item.NeedsReview).Path);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("mov")]
    [InlineData("mkv")]
    [InlineData("flv")]
    [InlineData("m4a")]
    [Trait("Category", "LongRunning")]
    [Trait("Category", "Synthetic")]
    public async Task Native_muxer_splits_a_synthetic_stream_without_restarting_the_encoder(string extension)
    {
        var folder = Directory.CreateTempSubdirectory("luma-split-");
        try
        {
            using var host = new ObsHostClient();
            var name = $"first.{extension}";
            var path = Path.Combine(folder.FullName, name);
            var request = SyntheticRequest(path);
            if (extension == "m4a")
            {
                var probe = await host.PreflightAsync(request);
                Assert.True(probe.Ok);
                Assert.Equal(0, probe.Width);
                Assert.Equal(0, probe.Height);
            }
            await host.StartAsync(request);
            Assert.True(host.GetStatus().NativeSegments);
            Assert.Contains(extension == "mov" ? name + ".partial.mkv" : name, RecordingJournal.Pending(folder.FullName));
            await Task.Delay(TimeSpan.FromSeconds(67));
            // Also cover a boundary observed for the first time in the stop response.
            if (extension != "flv") await host.RefreshStatusAsync();
            Assert.False(host.GetStatus().BlackScreen);
            Assert.False(host.GetStatus().AudioSilent);
            var result = await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(120));
            Assert.True(result.Verified, result.Status.Warning);
            Assert.False(result.MovFallback);
            var files = folder.GetFiles($"*.{extension}");
            Assert.Equal(2, files.Length);
            Assert.NotEqual(name, Path.GetFileName(result.OutputPath));
            Assert.True(result.Status.EncodedDuration > TimeSpan.FromMinutes(1));
            Assert.InRange(result.Duration.TotalSeconds, 0.1, 15);
            Assert.Empty(RecordingJournal.Pending(folder.FullName));
            var first = LibraryFileInfo.TryGet(path);
            Assert.NotNull(first);
            Assert.InRange(first.Value.TotalSeconds, 58, 66);
            foreach (var file in files)
            {
                var media = await MediaDetails.ReadAsync(file.FullName);
                Assert.True(media.Duration > TimeSpan.Zero);
                if (extension == "m4a")
                {
                    Assert.Empty(media.VideoCodec);
                    Assert.Equal("aac", Assert.Single(media.Audio).Codec, ignoreCase: true);
                }
                else Assert.NotEmpty(media.VideoCodec);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Host_records_playable_mp4()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-test-{Guid.NewGuid():N}.mp4");
        using var host = new ObsHostClient();
        try
        {
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.Display },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = false,
                CaptureMicrophone = false
            });

            await Task.Delay(1500);
            var stopTask = host.StopAsync();
            var sawStatus = false;
            while (!stopTask.IsCompleted)
            {
                sawStatus |= await host.TryRefreshStatusAsync();
                await Task.Delay(20);
            }

            var result = await stopTask;
            Assert.True(sawStatus, "停录期间 status 查询没有返回。");
            Assert.True(File.Exists(result.OutputPath), "录制结束后应留下文件。");
            Assert.True(new FileInfo(result.OutputPath).Length > 1024, "成片过小，可能没有写入媒体数据。");
            Assert.False(string.Equals(result.Status.EncoderName, "hardware", StringComparison.Ordinal));
            Assert.False(string.IsNullOrWhiteSpace(result.Status.EncoderName));
            Assert.NotEqual("obs_qsv11", result.Status.EncoderName);
            if (result.Status.UsedHardware)
            {
                Assert.Contains(result.Status.EncoderName, new[] { "h264_texture_amf", "jim_nvenc", "ffmpeg_nvenc", "obs_qsv11_v2" });
                Assert.DoesNotContain("回退", result.Status.Warning ?? "");
            }
            else
            {
                Assert.Equal("obs_x264", result.Status.EncoderName);
                Assert.Contains("回退", result.Status.Warning ?? "");
            }
            Assert.True(result.Duration.TotalSeconds > 0.3);
            Assert.Equal(30, result.Status.EffectiveFps, 0);
            var fileDuration = MediaProbe.TryDuration(result.OutputPath);
            Assert.True(fileDuration > TimeSpan.Zero);
            Assert.True(Math.Abs(fileDuration.TotalSeconds - result.Duration.TotalSeconds) <= 1.5);
            Assert.False(string.Equals(result.Status.EncoderName, "hardware", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        }
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Host_records_display_through_gdi_capture()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-gdi-{Guid.NewGuid():N}.mp4");
        using var host = new ObsHostClient();
        try
        {
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.Display },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = false,
                CaptureMicrophone = false,
                DisplayCapture = DisplayCaptureMethod.Gdi
            });

            await Task.Delay(1500);
            var result = await host.StopAsync();
            Assert.True(new FileInfo(result.OutputPath).Length > 1024, "GDI 采集的成片过小。");
            Assert.True(MediaProbe.TryDuration(result.OutputPath) > TimeSpan.Zero);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        }
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Host_splits_system_and_microphone_tracks_and_repair_keeps_them()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-tracks-{Guid.NewGuid():N}.mp4");
        using var host = new ObsHostClient();
        string? repaired = null;
        try
        {
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.Display },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = true,
                CaptureMicrophone = true,
                MicrophoneDeviceId = "default",
                SystemVolume = 0.8,
                MicrophoneVolume = 1.2,
                NoiseSuppression = true
            });
            var started = host.GetStatus();
            await Task.Delay(800);
            await host.SetVolumeAsync(1.0, 0.5);
            await host.TryRefreshStatusAsync();
            var live = host.GetStatus();
            Assert.False(live.OutputLost);
            Assert.InRange(live.SystemLevel, 0, 1);
            Assert.InRange(live.MicrophoneLevel, 0, 1);
            await Task.Delay(800);
            var result = await host.StopAsync();

            var micMissing = (started.Warning ?? "").Contains("麦克风", StringComparison.Ordinal)
                && !(started.Warning ?? "").Contains("降噪", StringComparison.Ordinal);
            var expectedTracks = micMissing ? 1 : 3;
            Assert.Equal(expectedTracks, AudioStreams(result.OutputPath));

            repaired = await new MediaEditor().RepairAsync(result.OutputPath);
            Assert.Equal(expectedTracks, AudioStreams(repaired));
        }
        finally
        {
            foreach (var file in new[] { path, repaired })
            {
                try { if (file is not null && File.Exists(file)) File.Delete(file); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Display_recording_includes_screen_ink()
    {
        if (ObsHostClient.FindHost() is null || FfmpegLocator.Find() is not { } ffmpeg)
        {
            return;
        }

        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-ink-{Guid.NewGuid():N}.mp4");
        var frame = Path.ChangeExtension(path, ".png");
        using var host = new ObsHostClient();

        // Like the app's UI thread, the overlay's thread must pump messages: capture skips windows of a hung thread.
        var drawn = new TaskCompletionSource();
        uint inkThread = 0;
        var pump = new Thread(() =>
        {
            inkThread = GetCurrentThreadId();
            using var ink = new Luma.App.Views.ScreenInkOverlay(0, 0, width, height);
            ink.SetDrawing(true);
            var band = height / 2;
            for (var y = band - 30; y <= band + 30; y += 2)
            {
                SendMessage(ink.Handle, 0x201, 1, Pack(width / 4, y));
                SendMessage(ink.Handle, 0x200, 1, Pack(width * 3 / 4, y));
                SendMessage(ink.Handle, 0x202, 0, Pack(width * 3 / 4, y));
            }

            ink.SetPen("#3B82F6", 8);
            Zigzag(ink.Handle, height / 4);
            ink.SetPen("#22C55E", 8);
            Zigzag(ink.Handle, height * 3 / 4);
            ink.Undo();
            ink.SetDrawing(false);
            drawn.SetResult();
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                DispatchMessage(ref message);
            }
        }) { IsBackground = true };
        pump.SetApartmentState(ApartmentState.STA);
        pump.Start();
        try
        {
            await drawn.Task;
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.Display },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = false,
                CaptureMicrophone = false
            });
            await Task.Delay(1500);
            var result = await host.StopAsync();

            var grab = Process.Start(new ProcessStartInfo(ffmpeg, $"-y -ss 1 -i \"{result.OutputPath}\" -frames:v 1 \"{frame}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            })!;
            await grab.StandardError.ReadToEndAsync();
            await grab.WaitForExitAsync();
            using var image = new System.Drawing.Bitmap(frame);
            var pixel = image.GetPixel(image.Width / 2, image.Height / 2);
            Assert.True(pixel.R > 150 && pixel.G < 100 && pixel.B < 100, $"Expected the red ink band in the recording, got {pixel}.");
            var blue = image.GetPixel(image.Width / 2, image.Height / 4);
            Assert.True(blue.B > 150 && blue.R < 120, $"Expected the blue stroke in the recording, got {blue}.");
            var undone = image.GetPixel(image.Width / 2, image.Height * 3 / 4);
            Assert.False(undone.G > 150 && undone.R < 100 && undone.B < 120, $"The undone green stroke is still in the recording: {undone}.");
        }
        finally
        {
            PostThreadMessage(inkThread, 0x12, 0, 0);
            pump.Join(5000);
            foreach (var file in new[] { path, frame })
            {
                try { if (File.Exists(file)) File.Delete(file); } catch { /* ignore */ }
            }
        }
    }

    private static nint Pack(int x, int y) => (y << 16) | (x & 0xFFFF);

    // One stroke that fills a 60-pixel band across the middle half of the screen.
    private static void Zigzag(nint hwnd, int band)
    {
        var left = GetSystemMetrics(0) / 4;
        var right = GetSystemMetrics(0) * 3 / 4;
        SendMessage(hwnd, 0x201, 1, Pack(left, band - 30));
        for (var y = band - 30; y <= band + 30; y += 4)
        {
            SendMessage(hwnd, 0x200, 1, Pack(left, y));
            SendMessage(hwnd, 0x200, 1, Pack(right, y));
        }

        SendMessage(hwnd, 0x202, 0, Pack(right, band + 30));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, nint hwnd, uint min, uint max);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref NativeMessage message);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint thread, uint msg, nint wParam, nint lParam);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static int AudioStreams(string file)
    {
        var described = MediaProbe.Describe(file);
        var count = 0;
        for (var at = described.IndexOf("Audio:", StringComparison.Ordinal); at >= 0; at = described.IndexOf("Audio:", at + 6, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Host_records_audio_only_m4a()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-audio-{Guid.NewGuid():N}.m4a");
        using var host = new ObsHostClient();
        try
        {
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.AudioOnly },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = true,
                CaptureMicrophone = false
            });

            await Task.Delay(1200);
            var result = await host.StopAsync();
            Assert.True(File.Exists(result.OutputPath));
            Assert.EndsWith(".m4a", result.OutputPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(new FileInfo(result.OutputPath).Length > 256);
            var described = MediaProbe.Describe(result.OutputPath);
            Assert.Contains("Audio:", described);
            Assert.DoesNotContain("Video:", described);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        }
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Killed_host_leaves_a_file_that_repair_can_open()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-kill-{Guid.NewGuid():N}.mp4");
        var before = Process.GetProcessesByName("Luma.ObsHost").Select(item => item.Id).ToHashSet();
        using var host = new ObsHostClient();
        try
        {
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.Display },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = false,
                CaptureMicrophone = false
            });
            // Hybrid MP4 writes a fragment per keyframe interval, so wait for the first one to reach the disk.
            for (var waited = 0; waited < 10000 && !(File.Exists(path) && new FileInfo(path).Length > 1024); waited += 250)
            {
                await Task.Delay(250);
            }

            var sizeBeforeKill = File.Exists(path) ? new FileInfo(path).Length : -1;
            var created = Process.GetProcessesByName("Luma.ObsHost").First(item => !before.Contains(item.Id));
            created.Kill(entireProcessTree: true);
            await Task.Delay(400);
            var partial = path;
            var leftovers = Directory.GetFiles(Path.GetTempPath(), "luma-obs-kill-*");
            Assert.True(File.Exists(partial), "beforeKill=" + sizeBeforeKill + " left " + string.Join(", ", leftovers));
            Assert.True(new FileInfo(partial).Length > 1024, $"before kill {sizeBeforeKill} bytes, after {new FileInfo(partial).Length}");
            var repaired = await new MediaEditor().RepairAsync(partial);
            Assert.True(File.Exists(repaired));
            Assert.True(new FileInfo(repaired).Length > 0);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
            foreach (var extra in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "*"))
            {
                try { File.Delete(extra); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    [Trait("Category", "LongRunning")]
    [Trait("Category", "DesktopCapture")]
    public async Task Five_minute_display_recording_stays_within_one_second()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"luma-obs-5min-{Guid.NewGuid():N}.mp4");
        using var host = new ObsHostClient();
        try
        {
            await host.StartAsync(new RecordingRequest
            {
                OutputPath = path,
                Target = new CaptureTarget { Mode = CaptureMode.Display },
                Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                CaptureSystemAudio = true,
                CaptureMicrophone = false
            });
            await Task.Delay(TimeSpan.FromMinutes(5));
            var result = await host.StopAsync();
            var fileDuration = MediaProbe.TryDuration(result.OutputPath);
            var described = MediaProbe.Describe(result.OutputPath);
            Assert.Contains("Video:", described);
            Assert.Contains("Audio:", described);
            Assert.True(Math.Abs(fileDuration.TotalSeconds - result.Duration.TotalSeconds) <= 1);
            Assert.False(string.Equals(result.Status.EncoderName, "hardware", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        }
    }

    [Fact]
    [Trait("Category", "DesktopCapture")]
    public async Task Lan_address_start_stop_writes_only_on_this_pc()
    {
        if (ObsHostClient.FindHost() is null)
        {
            return;
        }

        var folder = Path.Combine(Path.GetTempPath(), "luma-lan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var storePath = Path.Combine(folder, "settings.json");
        var store = new SettingsStore(storePath);
        var settings = new AppSettings();
        settings.Lan.Enabled = true;
        settings.Lan.Port = FreePort();
        settings.SaveFolder = folder;
        using var host = new ObsHostClient();
        using var server = new LanServer(store, () => settings);
        server.SessionCommand += async payload =>
        {
            var route = payload.GetProperty("path").GetString() ?? "";
            if (route.EndsWith("/start", StringComparison.Ordinal))
            {
                var output = Path.Combine(folder, "lan-take.mp4");
                await host.StartAsync(new RecordingRequest
                {
                    OutputPath = output,
                    Target = new CaptureTarget { Mode = CaptureMode.Display },
                    Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
                    CaptureSystemAudio = false,
                    CaptureMicrophone = false
                });
                return JsonSerializer.SerializeToElement(new { ok = true });
            }

            if (route.EndsWith("/stop", StringComparison.Ordinal))
            {
                var result = await host.StopAsync();
                return JsonSerializer.SerializeToElement(new { ok = true, path = result.OutputPath });
            }

            return JsonSerializer.SerializeToElement(new { ok = true });
        };
        server.StartForTests();
        Assert.True(server.IsRunning, server.LastError);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var root = $"http://127.0.0.1:{settings.Lan.Port}";
        Assert.Equal(root, Assert.Single(server.BoundUrls));
        var page = await client.GetStringAsync(root + "/");
        Assert.Contains("Luma", page);
        var started = await client.PostAsync(root + "/api/v1/session/start", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        await Task.Delay(1200);
        var stopped = await client.PostAsync(root + "/api/v1/session/stop", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.True(stopped.IsSuccessStatusCode, await stopped.Content.ReadAsStringAsync());
        var files = Directory.GetFiles(folder, "*.mp4");
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.StartsWith(folder, file, StringComparison.OrdinalIgnoreCase));
        foreach (var file in files)
        {
            try { File.Delete(file); } catch { /* ignore */ }
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
