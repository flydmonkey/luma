using System.Diagnostics;
using System.Globalization;
using Luma.Core.Localization;

namespace Luma.Core.Library;

public enum LibraryBatchAction { Compress, Export, Rename }
public enum LibraryBatchIssue { None, Missing, Changed, Busy, InvalidName, Conflict, Unchanged }

public sealed record LibraryBatchSource(LibraryItem Item, MediaFingerprint? Version);
public sealed record LibraryBatchEntry(LibraryBatchSource Source, string? Destination, LibraryBatchIssue Issue)
{
    public string Path => Source.Item.Path;
    public bool Ready => Issue == LibraryBatchIssue.None;
}

public static class LibraryBatch
{
    // Number in the same order the library displays across pages. A skipped row
    // keeps its number so the confirmation and the eventual filenames agree.
    public static LibraryBatchEntry[] Plan(IReadOnlyList<LibraryBatchSource> selection, LibraryBatchAction action,
        Func<string, bool> busy, string? directory = null, string prefix = "", int first = 1,
        CancellationToken token = default)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new LibraryBatchEntry[selection.Count];
        for (var i = 0; i < selection.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var source = selection[i];
            var path = source.Item.Path;
            string? destination = null;
            var issue = LibraryBatchIssue.None;
            if (action == LibraryBatchAction.Rename)
            {
                var name = prefix + ((long)first + i).ToString("D3", CultureInfo.InvariantCulture) + Extension(path);
                if (first < 1 || !ValidName(name)) issue = LibraryBatchIssue.InvalidName;
                else
                {
                    destination = Path.Combine(Path.GetDirectoryName(path)!, name);
                    if (string.Equals(path, destination, StringComparison.OrdinalIgnoreCase))
                        issue = LibraryBatchIssue.Unchanged;
                    else if (!reserved.Add(destination) || RenameConflict(destination))
                        issue = LibraryBatchIssue.Conflict;
                }
            }
            else if (action == LibraryBatchAction.Export)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(directory);
                var extension = Extension(path);
                var stem = Path.GetFileName(path)[..^extension.Length];
                destination = Path.Combine(directory, Path.GetFileName(path));
                for (var number = 2; Path.Exists(destination) || !reserved.Add(destination); ++number)
                {
                    token.ThrowIfCancellationRequested();
                    destination = Path.Combine(directory, $"{stem} ({number}){extension}");
                }
            }

            if (source.Item.Missing || !File.Exists(path)) issue = LibraryBatchIssue.Missing;
            else if (busy(path) || destination is not null && busy(destination)) issue = LibraryBatchIssue.Busy;
            else if (source.Version is not { FileId: > 0 } version || MediaFingerprint.TryCapture(path) != version)
                issue = LibraryBatchIssue.Changed;
            result[i] = new(source, destination, issue);
        }
        return result;
    }

    private static string Extension(string path)
    {
        const string partialMov = ".mov.partial.mkv";
        return path.EndsWith(partialMov, StringComparison.OrdinalIgnoreCase)
            ? path[^partialMov.Length..] : Path.GetExtension(path);
    }

    private static bool ValidName(string name)
    {
        if (name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var device = name.Split('.')[0].Trim().ToUpperInvariant();
        return device is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
              device.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(device[3]));
    }

    private static bool RenameConflict(string path) =>
        Path.Exists(path) || Path.Exists(LibraryPaths.PosterFor(path));

    public static MediaFingerprint Verify(LibraryBatchEntry entry)
    {
        var source = entry.Source;
        if (!entry.Ready || source.Item.Missing || source.Version is not { } version ||
            source.Item.Stamp is { } stamp && stamp != LibraryFileStamp.From(new FileInfo(entry.Path)))
            throw new IOException(CoreText.F("job.changed", Path.GetFileName(entry.Path)));
        version.Verify(entry.Path);
        return version;
    }

    public static string Rename(LibraryCatalog catalog, LibraryBatchEntry entry)
    {
        var destination = entry.Destination ?? throw new ArgumentException(nameof(entry));
        if (!string.Equals(Path.GetDirectoryName(destination), Path.GetDirectoryName(entry.Path),
                StringComparison.OrdinalIgnoreCase) || RenameConflict(destination))
            throw new IOException(CoreText.F("job.changed", Path.GetFileName(destination)));
        Verify(entry);
        // Use the catalog's no-overwrite move so posters, durations, pending
        // markers and recording bookmarks all follow their original media.
        return catalog.Rename(entry.Path, Path.GetFileNameWithoutExtension(destination));
    }

    public static async Task<string> ExportAsync(LibraryBatchEntry entry, CancellationToken token,
        IProgress<double>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var destination = entry.Destination ?? throw new ArgumentException(nameof(entry));
        if (Path.Exists(destination)) throw new IOException(CoreText.F("job.changed", Path.GetFileName(destination)));
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".luma-export-{Guid.NewGuid():N}.tmp");
        // Hold a read lease through publication. The selected file cannot be
        // replaced or rewritten while its bytes are being copied.
        await using var input = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var expected = Verify(entry);
        var owned = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                owned = true;
                var buffer = new byte[256 * 1024];
                var lastUpdate = Stopwatch.StartNew();
                progress?.Report(0);
                while (true)
                {
                    var count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (count == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (lastUpdate.ElapsedMilliseconds < 100) continue;
                    progress?.Report((double)input.Position / Math.Max(1, expected.Bytes));
                    lastUpdate.Restart();
                }
                await output.FlushAsync(token).ConfigureAwait(false);
                if (output.Length != expected.Bytes) throw new IOException(CoreText.T("stop.invalid"));
            }
            File.SetLastWriteTimeUtc(temporary, new DateTime(expected.LastWriteTicks, DateTimeKind.Utc));
            expected.Verify(entry.Path);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: false);
            owned = false;
            progress?.Report(1);
            return destination;
        }
        finally
        {
            if (owned)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
