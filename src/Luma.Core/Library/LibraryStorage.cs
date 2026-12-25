using System.ComponentModel;
using System.Security.Cryptography;

namespace Luma.Core.Library;

public sealed partial class LibraryItem
{
    private string _duplicateText = "";
    public string DuplicateText
    {
        get => _duplicateText;
        set
        {
            if (_duplicateText == value) return;
            _duplicateText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DuplicateText)));
        }
    }
}

public sealed record StorageByFormat(string Extension, int Count, long Bytes);

public sealed record LibraryUsage(int Count, long Bytes, IReadOnlyList<StorageByFormat> Formats)
{
    public static LibraryUsage Measure(IReadOnlyList<LibraryItem> items)
    {
        var rows = items.Where(i => !i.Missing)
            .GroupBy(i => Path.GetExtension(i.Path).TrimStart('.').ToUpperInvariant())
            .Select(g => new StorageByFormat(g.Key, g.Count(), g.Sum(i => i.SizeBytes)))
            .OrderByDescending(g => g.Bytes).ThenBy(g => g.Extension, StringComparer.Ordinal).ToArray();
        return new(rows.Sum(row => row.Count), rows.Sum(row => row.Bytes), rows);
    }
}

public sealed record DuplicateSet(long BytesPerFile, IReadOnlyList<string> Paths);
public sealed record DuplicateReport(IReadOnlyList<DuplicateSet> Groups, int Skipped)
{
    public long ExtraBytes => Groups.Sum(group => group.BytesPerFile * (group.Paths.Count - 1));
}

/// <summary>Compares same-size candidates only. No changes to media or on-disk indexes.</summary>
public sealed class DuplicateScanner
{
    private const int PrefixSize = 64 * 1024;
    private readonly SemaphoreSlim _slot = new(1);
    private sealed record Candidate(LibraryItem Item, MediaFingerprint Version, string Prefix, string? Digest);
    private Dictionary<string, (MediaFingerprint Version, string Prefix, string? Digest)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<DuplicateReport> ScanAsync(IReadOnlyList<LibraryItem> items, CancellationToken token = default)
    {
        await _slot.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var groups = new List<DuplicateSet>();
            var next = new Dictionary<string, (MediaFingerprint, string, string?)>(StringComparer.OrdinalIgnoreCase);
            var skipped = 0;
            var seen = new HashSet<(uint, ulong)>();
            var prefix = new byte[PrefixSize];
            foreach (var size in items.Where(i => !i.Missing && !i.NeedsReview && i.SizeBytes > 0)
                .GroupBy(i => i.SizeBytes).Where(g => g.Count() > 1).OrderByDescending(g => g.Key))
            {
                var candidates = new List<Candidate>();
                foreach (var item in size)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var version = MediaFingerprint.Capture(item.Path);
                        if (version.FileId == 0 || version.Bytes != size.Key ||
                            item.Stamp is { } stamp && stamp.Written != version.LastWriteTicks)
                        {
                            skipped++;
                            continue;
                        }
                        // Two directory entries for a single hard-linked file consume no extra space.
                        if (!seen.Add((version.Volume, version.FileId))) continue;
                        Candidate candidate;
                        if (_cache.TryGetValue(item.Path, out var saved) && saved.Version == version)
                            candidate = new(item, version, saved.Prefix, saved.Digest);
                        else
                        {
                            await using var file = Open(item.Path);
                            var count = (int)Math.Min(size.Key, PrefixSize);
                            await file.ReadExactlyAsync(prefix.AsMemory(0, count), token).ConfigureAwait(false);
                            var key = Convert.ToHexString(SHA256.HashData(prefix.AsSpan(0, count)));
                            version.Verify(item.Path);
                            candidate = new(item, version, key, count == size.Key ? key : null);
                        }
                        next[item.Path] = (version, candidate.Prefix, candidate.Digest);
                        candidates.Add(candidate);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
                }

                foreach (var match in candidates.GroupBy(i => i.Prefix).Where(g => g.Count() > 1))
                {
                    var confirmed = new List<(string Digest, string Path)>();
                    foreach (var candidate in match)
                    {
                        token.ThrowIfCancellationRequested();
                        var path = candidate.Item.Path;
                        try
                        {
                            var digest = candidate.Digest;
                            if (digest is null)
                            {
                                await using var file = Open(path);
                                digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
                            }
                            candidate.Version.Verify(path);
                            next[path] = (candidate.Version, candidate.Prefix, digest);
                            confirmed.Add((digest, path));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
                    }
                    foreach (var set in confirmed.GroupBy(c => c.Digest).Where(g => g.Count() > 1))
                        groups.Add(new(size.Key, set.Select(c => c.Path).ToArray()));
                }
            }
            token.ThrowIfCancellationRequested();
            _cache = next;
            return new(groups, skipped);
        }
        finally { _slot.Release(); }
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, PrefixSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
}
