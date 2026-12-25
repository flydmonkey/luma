using Luma.Core.Library;
using Luma.Media;

namespace Luma.App.Services;

internal sealed class LibraryService
{
    private readonly Dictionary<string, LibraryFileStamp> _failed = new(StringComparer.OrdinalIgnoreCase);
    private const int FailedProbeLimit = 512;
    private readonly SemaphoreSlim _probeSlot = new(1);

    public Task<IReadOnlyList<LibraryItem>> LoadAsync(string folder, IReadOnlyList<LibraryItem> previous,
        IReadOnlySet<string>? changes, CancellationToken token) => Task.Run(() =>
    {
        var catalog = new LibraryCatalog();
        var items = changes is null ? catalog.List(folder, token) : catalog.Update(folder, previous, changes, token);
        LibraryOrganization.Attach(folder, items, changes, token);
        return items;
    }, token);

    public Task ProbeAsync(string folder, IEnumerable<LibraryItem> items, Action<LibraryItem, TimeSpan> report,
        CancellationToken token) => Task.Run(async () =>
    {
        var batch = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var versions = new Dictionary<string, LibraryFileStamp>(StringComparer.OrdinalIgnoreCase);
        await _probeSlot.WaitAsync(token);
        try
        {
            var flushAt = Environment.TickCount64 + 2000;
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(item.Path);
                if (!info.Exists) continue;
                var stamp = LibraryFileStamp.From(info);
                if (_failed.TryGetValue(item.Path, out var last) && last == stamp) continue;
                var duration = await MediaProbe.TryDurationAsync(item.Path, token);
                token.ThrowIfCancellationRequested();
                info.Refresh();
                if (!info.Exists || LibraryFileStamp.From(info) != stamp) continue;
                if (duration <= TimeSpan.Zero)
                {
                    if (_failed.Count >= FailedProbeLimit && !_failed.ContainsKey(item.Path))
                        _failed.Remove(_failed.Keys.First());
                    _failed[item.Path] = stamp;
                    continue;
                }

                _failed.Remove(item.Path);
                batch[info.Name] = duration;
                versions[info.Name] = stamp;
                report(item, duration);
                if (batch.Count >= 32 || Environment.TickCount64 >= flushAt)
                {
                    LibraryFileInfo.RememberBatch(folder, batch, versions);
                    batch.Clear();
                    versions.Clear();
                    flushAt = Environment.TickCount64 + 2000;
                }
            }
        }
        finally
        {
            try { LibraryFileInfo.RememberBatch(folder, batch, versions); }
            finally { _probeSlot.Release(); }
        }
    }, token);
}
