using Luma.Core.Session;

namespace Luma.Core.Tests;

public sealed class RecordingSpaceEstimateTests
{
    private const long Reserve = DiskSpaceRules.StopBelowBytes;
    private const long MB = 1_000_000;

    // 7840 kb/s video plus one 160 kb/s audio track is exactly 1 MB per second.
    private static RecordingSpaceEstimator Create(bool mov = false, int minutes = 0, int megabytes = 0) =>
        new(CaptureMode.Display, 7840, true, false, mov, minutes, megabytes);

    private static EngineStatus Snapshot(long? size, double seconds, string path = "a.mp4",
        SessionPhase phase = SessionPhase.Recording, double? segmentSeconds = null) => new()
    {
        Phase = phase, OutputPath = path, SizeBytes = size, EncodedDuration = TimeSpan.FromSeconds(seconds),
        NativeSegments = segmentSeconds.HasValue, SegmentDuration = TimeSpan.FromSeconds(segmentSeconds ?? 0)
    };

    [Fact]
    public void Start_and_stop_use_different_gates_but_keep_the_same_saving_reserve()
    {
        var space = Create();
        space.RefreshSpace(DiskSpaceRules.RefuseBelowBytes - 1);
        Assert.Equal(DiskVerdict.Full, space.Estimate(true)!.Value.Verdict);
        Assert.Equal(TimeSpan.Zero, space.Estimate(true)!.Value.Remaining);
        Assert.Equal(DiskVerdict.Low, space.Estimate(false)!.Value.Verdict);
        space.RefreshSpace(Reserve + 600 * MB);
        Assert.Equal(DiskVerdict.Ok, space.Estimate(true)!.Value.Verdict);
        Assert.Equal(TimeSpan.FromMinutes(10), space.Estimate(true)!.Value.Remaining);
        space.RefreshSpace(Reserve + 599 * MB);
        Assert.Equal(DiskVerdict.Low, space.Estimate(true)!.Value.Verdict);
        space.RefreshSpace(Reserve - 1);
        Assert.Equal(DiskVerdict.Full, space.Estimate(false)!.Value.Verdict);
        Assert.Equal(TimeSpan.Zero, space.Estimate(false)!.Value.Remaining);
    }

    [Theory]
    [InlineData(CaptureMode.AudioOnly, true, true, 20000)]
    [InlineData(CaptureMode.AudioOnly, false, true, 20000)]
    [InlineData(CaptureMode.Display, true, true, 1060000)]
    [InlineData(CaptureMode.Window, true, false, 1020000)]
    [InlineData(CaptureMode.Region, false, false, 1020000)]
    public void Nominal_rate_matches_the_host_mix_and_separate_tracks(CaptureMode mode, bool system, bool mic, int rate)
    {
        var space = new RecordingSpaceEstimator(mode, 8000, system, mic);
        space.RefreshSpace(Reserve + rate * 3600L);
        Assert.Equal((double)rate, space.Estimate(false)!.Value.BytesPerSecond);
        Assert.Equal(TimeSpan.FromHours(1), space.Estimate(false)!.Value.Remaining);
    }

    [Fact]
    public void Sampled_file_writes_replace_the_nominal_rate_without_subtracting_twice()
    {
        var space = Create();
        space.RefreshSpace(Reserve + 100 * MB);
        space.Observe(Snapshot(4 * MB, 2));
        Assert.Equal(TimeSpan.FromSeconds(96), space.Estimate(false)!.Value.Remaining);
        space.Observe(Snapshot(20 * MB, 10));
        Assert.Equal(TimeSpan.FromSeconds(40), space.Estimate(false)!.Value.Remaining);
        space.RefreshSpace(Reserve + 80 * MB);
        space.Observe(Snapshot(20 * MB, 10));
        space.Observe(Snapshot(null, 11));
        space.Observe(Snapshot(0, 12));
        Assert.Equal(TimeSpan.FromSeconds(40), space.Estimate(false)!.Value.Remaining);
        space.Observe(Snapshot(24 * MB, 12));
        Assert.Equal(TimeSpan.FromSeconds(38), space.Estimate(false)!.Value.Remaining);
    }

    [Fact]
    public void Pausing_does_not_count_wall_clock_time_or_treat_a_flush_as_a_bitrate_spike()
    {
        var space = Create();
        space.RefreshSpace(Reserve + 100 * MB);
        space.Observe(Snapshot(20 * MB, 10));
        space.Observe(Snapshot(22 * MB, 10, phase: SessionPhase.Paused));
        space.Observe(Snapshot(22 * MB, 10, phase: SessionPhase.Paused));
        Assert.Equal(TimeSpan.FromSeconds(39), space.Estimate(false)!.Value.Remaining);
        space.Observe(Snapshot(38 * MB, 18));
        Assert.Equal(TimeSpan.FromSeconds(31), space.Estimate(false)!.Value.Remaining);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Segment_rollover_carries_the_rate_but_resets_the_file_clock_and_length(bool native)
    {
        var space = Create();
        space.RefreshSpace(Reserve + 100 * MB);
        space.Observe(Snapshot(20 * MB, 10));
        space.Observe(Snapshot(2 * MB, native ? 12 : 2, "b.mp4", segmentSeconds: native ? 2 : null));
        Assert.Equal(TimeSpan.FromSeconds(39), space.Estimate(false)!.Value.Remaining);
        space.Observe(Snapshot(10 * MB, native ? 20 : 10, "b.mp4", segmentSeconds: native ? 10 : null));
        var rate = space.Estimate(false)!.Value.BytesPerSecond;
        Assert.InRange(rate, 1_000_001d, 1_999_999d);
        Assert.Equal(70 * MB / rate, space.Estimate(false)!.Value.Remaining.TotalSeconds, 5);
    }

    [Fact]
    public void Mov_reserves_space_for_the_in_progress_mkv_and_its_copy_until_the_next_cut()
    {
        var space = Create(mov: true);
        space.RefreshSpace(Reserve + 600 * MB);
        Assert.Equal(TimeSpan.FromSeconds(300), space.Estimate(true)!.Value.Remaining);
        space.Observe(Snapshot(10 * MB, 10, "a.mov.partial.mkv"));
        Assert.Equal(TimeSpan.FromSeconds(290), space.Estimate(false)!.Value.Remaining);
        space.RefreshSpace(Reserve + 8 * MB);
        Assert.Equal(TimeSpan.Zero, space.Estimate(false)!.Value.Remaining);
        Assert.Equal(DiskVerdict.Low, space.Estimate(false)!.Value.Verdict);
        var split = Create(mov: true, minutes: 1);
        split.RefreshSpace(Reserve + 600 * MB);
        Assert.Equal(TimeSpan.FromSeconds(540), split.Estimate(true)!.Value.Remaining);
        var sizeSplit = Create(mov: true, minutes: 1, megabytes: 20);
        sizeSplit.RefreshSpace(Reserve + 600 * MB);
        Assert.Equal(600 - 20 * 1048576d / MB, sizeSplit.Estimate(true)!.Value.Remaining.TotalSeconds, 5);
    }

    [Fact]
    public void Missing_volume_does_not_keep_a_stale_estimate_or_simulate_a_full_disk()
    {
        var space = new RecordingSpaceEstimator(CaptureMode.AudioOnly, 35000, true, true, stageMov: true);
        Assert.Null(space.Estimate(true));
        space.RefreshSpace(long.MaxValue);
        Assert.Equal(TimeSpan.MaxValue, space.Estimate(true)!.Value.Remaining);
        space.RefreshSpace(null);
        Assert.Null(space.Estimate(false));
        space.RefreshSpace(Reserve + 20000L * 25);
        Assert.Equal(TimeSpan.FromSeconds(25), space.Estimate(false)!.Value.Remaining);
    }
}
