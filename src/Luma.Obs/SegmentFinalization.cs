using System.Collections.Concurrent;
using Luma.Core.Library;
using Luma.Media;

namespace Luma.Obs;

/// <summary>Finalize closed segments in order, without holding the OBS pipe or blocking capture.</summary>
internal sealed class SegmentFinalization
{
    private readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.OrdinalIgnoreCase);
    private Task _tail = Task.CompletedTask;
    private bool _needsReview;
    private bool _movFallback;

    public bool IsActive(string path) => _active.ContainsKey(path);

    // Queue and Drain are called in wire order. The worker only touches the thread-safe active set.
    public void Queue(string path, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(path) || !_active.TryAdd(path, 0)) return;
        RecordingJournal.Begin(path);
        var previous = _tail;
        _tail = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try
            {
                var result = await RecordingFinalizer.FinalizeAsync(path, duration).ConfigureAwait(false);
                if (result?.MovFallback == true) _movFallback = true;
                if (result is not { Verified: true })
                {
                    _needsReview = true;
                    return;
                }

                if (!result.MovFallback) RecordingJournal.Complete(path);
                try { LibraryFileInfo.Remember(result.Path, duration); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Segment validation failed: {0}", ex.Message);
                _needsReview = true;
            }
            finally { _active.TryRemove(path, out _); }
        });
    }

    public async Task<(bool NeedsReview, bool MovFallback)> DrainAsync()
    {
        await _tail.ConfigureAwait(false);
        return (_needsReview, _movFallback);
    }
}
