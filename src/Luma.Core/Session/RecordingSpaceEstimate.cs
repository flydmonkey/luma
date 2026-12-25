namespace Luma.Core.Session;

public readonly record struct RecordingSpaceEstimate(TimeSpan Remaining, DiskVerdict Verdict, double BytesPerSecond);

/// <summary>One estimate per take, including all its segments. All inputs are snapshots supplied by the caller.</summary>
public sealed class RecordingSpaceEstimator
{
    private static readonly TimeSpan SampleWindow = TimeSpan.FromSeconds(8);
    private readonly bool _stageMov;
    private readonly int _segmentMinutes;
    private readonly int _segmentMegabytes;
    private double _rate;
    private bool _measured;
    private long? _free;
    private string? _file;
    private long _size;
    private TimeSpan _elapsed;
    private long _sampleSize;
    private TimeSpan _sampleTime;

    public RecordingSpaceEstimator(CaptureMode mode, int videoKbps, bool systemAudio, bool microphone,
        bool stageMov = false, int segmentMinutes = 0, int segmentMegabytes = 0)
    {
        var audioOnly = mode == CaptureMode.AudioOnly;
        // OBS always encodes a mix. Video with both inputs also has two isolated AAC tracks.
        var tracks = !audioOnly && systemAudio && microphone ? 3 : 1;
        _rate = ((audioOnly ? 0d : Math.Max(0, videoKbps)) + tracks * DiskSpaceRules.AudioKbpsPerTrack) * 125d;
        _stageMov = stageMov && !audioOnly;
        _segmentMinutes = segmentMinutes;
        _segmentMegabytes = segmentMegabytes;
    }

    /// <summary>Use the actual free space after the most recently observed write.</summary>
    public void RefreshSpace(long? freeBytes) => _free = freeBytes is { } bytes ? Math.Max(0, bytes) : null;

    public void Observe(EngineStatus status)
    {
        if (status.Phase is not (SessionPhase.Recording or SessionPhase.Paused) ||
            string.IsNullOrEmpty(status.OutputPath)) return;

        var elapsed = status.FileDuration;
        var size = status.SizeBytes.GetValueOrDefault();
        // The native muxer reports total elapsed time, but file length belongs to this segment only.
        // Manual rotation restarts the encoder clock. Keep the measured rate across either kind of cut.
        if (!string.Equals(status.OutputPath, _file, StringComparison.OrdinalIgnoreCase) ||
            (elapsed < _elapsed && size > 0 && size < _size))
        {
            _file = status.OutputPath;
            _sampleTime = _elapsed = TimeSpan.Zero;
            _sampleSize = _size = 0;
        }
        if (elapsed < _elapsed || size < _size) return; // a stale status or transient failure to stat the file
        if (_free is { } bytes) _free = Math.Max(0, bytes - (size - _size));
        _size = size;
        _elapsed = elapsed;
        if (status.Phase == SessionPhase.Paused)
        {
            // Account for a final buffer flush without treating the paused interval as a slow sample.
            _sampleSize = size;
            _sampleTime = elapsed;
            return;
        }

        var interval = elapsed - _sampleTime;
        var written = size - _sampleSize;
        if (interval < SampleWindow || written < 4096) return;
        var measured = written / interval.TotalSeconds;
        _rate = _measured ? _rate * 0.7 + measured * 0.3 : measured;
        _measured = true;
        _sampleSize = size;
        _sampleTime = elapsed;
    }

    public RecordingSpaceEstimate? Estimate(bool beforeStart)
    {
        if (_free is not { } bytes) return null;
        var floor = beforeStart ? DiskSpaceRules.RefuseBelowBytes : DiskSpaceRules.StopBelowBytes;
        if (bytes < floor) return new(TimeSpan.Zero, DiskVerdict.Full, _rate);

        // The start gate is higher than the stop threshold. Once admitted, the latter is the reserve.
        var usable = (double)(bytes - DiskSpaceRules.StopBelowBytes);
        if (_stageMov)
        {
            // During remux both the MKV and its MOV copy coexist. For split recordings reserve at most
            // one complete segment, including the current segment's bytes already on disk.
            var segment = double.PositiveInfinity;
            if (_segmentMinutes > 0) segment = _segmentMinutes * 60d * _rate;
            if (_segmentMegabytes > 0) segment = Math.Min(segment, _segmentMegabytes * 1048576d);
            usable -= Math.Min((usable + _size) / 2, Math.Max(_size, segment));
        }
        var seconds = Math.Max(0, usable / _rate);
        var duration = seconds >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
        var verdict = duration < DiskSpaceRules.LowBelow ? DiskVerdict.Low : DiskVerdict.Ok;
        return new(duration, verdict, _rate);
    }
}
