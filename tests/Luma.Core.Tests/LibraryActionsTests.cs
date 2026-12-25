using System.Runtime.InteropServices;
using Luma.Core.Library;
using Luma.Media;

namespace Luma.Core.Tests;

public sealed class LibraryActionsTests
{
    [Fact]
    public void Recycle_guard_exposes_the_shell_callback_and_vetoes_permanent_deletion()
    {
        var guard = new RecycleBin.RecycleGuard();
        var sink = Marshal.GetComInterfaceForObject(guard, typeof(RecycleBin.IFileOperationProgressSink));
        try
        {
            Assert.NotEqual(nint.Zero, sink);
            Assert.True(guard.PreDeleteItem(0, 0) < 0);
            Assert.True(guard.PreDeleteItem(0x10, 0) < 0);
            Assert.Equal(0, guard.PreDeleteItem(0x90, 0));
            guard.PostDeleteItem(0x90, 0, 0, 0);
            Assert.False(guard.Recycled);
            guard.PostDeleteItem(0x90, 0, -1, 1);
            Assert.False(guard.Recycled);
            guard.PostDeleteItem(0x90, 0, 0, 1);
            Assert.True(guard.Recycled);
            guard.PostDeleteItem(0x282, 0, 0x00270008, 1);
            Assert.True(guard.Recycled);
            guard.PostDeleteItem(0x202, 0, 0x00270008, 1);
            Assert.False(guard.Recycled);
        }
        finally { Marshal.Release(sink); }
    }

    [Fact]
    public void Recycle_failure_preserves_file_poster_and_index()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "demo.mp4");
            File.WriteAllText(path, "original");
            var poster = LibraryPaths.PreparePoster(path);
            File.WriteAllText(poster, "poster");
            LibraryFileInfo.Remember(path, TimeSpan.FromSeconds(4));
            var rejected = new LibraryCatalog(_ => throw new IOException("simulated unavailable recycle bin"));
            Assert.Throws<IOException>(() => rejected.Delete(path));
            var ignored = new LibraryCatalog(_ => { });
            Assert.Throws<IOException>(() => ignored.Delete(path));
            Assert.Equal("original", File.ReadAllText(path));
            Assert.Equal("poster", File.ReadAllText(poster));
            Assert.Equal(TimeSpan.FromSeconds(4), LibraryFileInfo.TryGet(path));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Removing_a_missing_entry_only_forgets_its_duration_and_never_touches_a_reappearing_file()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "demo.mp4");
            var poster = LibraryPaths.PreparePoster(path);
            File.WriteAllText(poster, "poster");
            LibraryFileInfo.Remember(path, TimeSpan.FromSeconds(4));
            var catalog = new LibraryCatalog(_ => throw new InvalidOperationException("unexpected recycling"));
            catalog.Delete(path, missing: true);
            Assert.Null(LibraryFileInfo.TryGet(path));
            Assert.Equal("poster", File.ReadAllText(poster));
            File.WriteAllText(path, "new");
            Assert.Throws<IOException>(() => catalog.Delete(path, missing: true));
            Assert.Equal("new", File.ReadAllText(path));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task History_keeps_the_actual_source_location_private_for_desktop_reveal()
    {
        using var jobs = new MediaJobQueue();
        var source = Path.GetFullPath("private-source.mp4");
        var ticket = jobs.Enqueue("trim", [source], (_, _) => Task.FromException<string>(new IOException("example")));
        var result = await ticket.Completion;
        Assert.Equal("error", result.Status);
        Assert.Equal(source, Assert.Single(jobs.Recent()).SourcePath);
        Assert.DoesNotContain("private-source.mp4", Luma.Core.Lan.LanControlApi.Ok(result));
    }

    [Fact]
    public void Details_report_the_video_encoder_and_every_audio_stream()
    {
        var details = MediaDetails.Parse("""
            Duration: 01:03:02.14, start: 0.000000, bitrate: 4290 kb/s
            Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p, 1920x1080, 29.97 fps, 30 tbr
              Metadata:
                encoder         : Lavc61.9.100 libx264
            Stream #0:1: Audio: aac (LC), 48000 Hz, stereo, fltp, 128 kb/s
              Metadata:
                encoder         : Lavc aac
            Stream #0:2(eng): Audio: aac (LC), 44100 Hz, mono, fltp, 96 kb/s
            Stream #0:3(und): Audio: ac3, 48000 Hz, 5.1(side), fltp, 384 kb/s
            """, 0);
        Assert.Equal(TimeSpan.FromSeconds(3782.14), details.Duration);
        Assert.Equal(4290, details.Kbps);
        Assert.Equal((1920, 1080, 29.97), (details.Width, details.Height, details.Fps));
        Assert.Equal("H264", details.VideoCodec);
        Assert.Equal("Lavc61.9.100 libx264", details.Encoder);
        Assert.Equal(new AudioStreamInfo("AAC", 48000, 2, 128), details.Audio[0]);
        Assert.Equal(new AudioStreamInfo("AAC", 44100, 1, 96), details.Audio[1]);
        Assert.Equal(new AudioStreamInfo("AC3", 48000, 6, 384), details.Audio[2]);
    }

    [Fact]
    public void Audio_metadata_ignores_cover_art_and_estimates_average_bitrate()
    {
        var details = MediaDetails.Parse("""
            Duration: 00:00:10.00, bitrate: N/A
            Stream #0:0: Audio: aac, 48000 Hz, 2 channels, fltp
            Stream #0:1: Video: mjpeg (Baseline), yuvj420p, 600x600 (attached pic)
            """, 160000);
        Assert.Equal("", details.VideoCodec);
        Assert.Equal(128, details.Kbps);
        Assert.Equal(2, Assert.Single(details.Audio).Channels);
    }
}
