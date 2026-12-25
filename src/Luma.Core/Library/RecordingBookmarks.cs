using System.Text.Json;
using System.Text.Json.Serialization;
using Luma.Core.Session;

namespace Luma.Core.Library;

public sealed record RecordingBookmark(TimeSpan Position, string Title = "")
{
    [JsonIgnore]
    public string Timecode => FormattableString.Invariant(
        $"{Position.Ticks / TimeSpan.TicksPerHour:00}:{Position.Minutes:00}:{Position.Seconds:00}.{Position.Milliseconds:000}");
}

/// <summary>Time offsets are relative to the media file, including native split recordings.</summary>
public static class RecordingBookmarks
{
    public const int TitleLimit = 120;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // Length and last write time keep changing while recording. Some muxers deny read handles
    // until stop, so use the creation timestamp when Windows cannot expose a file ID.
    private readonly record struct Identity(long Created, uint? Volume, ulong? FileId)
    {
        public static Identity For(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException(null, path);
            var version = MediaFingerprint.TryCapture(path);
            return new(info.CreationTimeUtc.Ticks, version?.Volume, version?.FileId);
        }

        public bool Matches(Identity other) => Created == other.Created &&
            (FileId is null or 0 || other.FileId is null or 0 || (Volume == other.Volume && FileId == other.FileId));
    }

    private sealed record Document(Identity File, RecordingBookmark[] Items);

    private static string Sidecar(string path) => Path.Combine(
        LibraryPaths.MetaFolder(Path.GetDirectoryName(path)!), "bookmarks",
        LibraryCatalog.IdFor(Path.GetFileName(path).ToUpperInvariant()) + ".json");

    public static async Task<RecordingBookmark> AddAsync(EngineStatus status)
    {
        if (status.Phase is not (SessionPhase.Recording or SessionPhase.Paused) || status.OutputLost ||
            string.IsNullOrWhiteSpace(status.OutputPath) || status.FileDuration < TimeSpan.Zero)
            throw new InvalidOperationException(Localization.CoreText.T("session.stop.idle"));

        // Reserve the write before leaving the dispatcher. A simultaneous MOV publication then
        // waits for this mark and transfers it with the earlier ones.
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var path = status.OutputPath;
                var file = Identity.For(path);
                var marks = Load(path, file);
                var existing = marks.FirstOrDefault(mark => mark.Position == status.FileDuration);
                if (existing is not null) return existing;
                var added = new RecordingBookmark(status.FileDuration);
                Write(path, file, marks.Append(added));
                return added;
            }).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    public static IReadOnlyList<RecordingBookmark> Read(string path, MediaFingerprint? expected = null)
    {
        Gate.Wait();
        try
        {
            expected?.Verify(path);
            return Load(path, Identity.For(path));
        }
        finally { Gate.Release(); }
    }

    public static void Save(string path, MediaFingerprint expected, IEnumerable<RecordingBookmark> items)
    {
        Gate.Wait();
        try
        {
            var file = Identity.For(path);
            expected.Verify(path);
            Write(path, file, items);
        }
        finally { Gate.Release(); }
    }

    private static RecordingBookmark[] Load(string path, Identity file) =>
        ReadDocument(path) is { } doc && file.Matches(doc.File) ? doc.Items : [];

    private static Document? ReadDocument(string path)
    {
        var sidecar = Sidecar(path);
        if (!File.Exists(sidecar)) return null;
        var doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(sidecar));
        if (doc?.Items is null || doc.Items.Any(mark => mark is null || mark.Position < TimeSpan.Zero))
            throw new InvalidDataException();
        return doc;
    }

    private static void Write(string path, Identity file, IEnumerable<RecordingBookmark> items)
    {
        var marks = items.Select(mark => mark with { Title = mark.Title?.Trim() ?? "" })
            .OrderBy(mark => mark.Position).ToArray();
        if (marks.Any(mark => mark.Position < TimeSpan.Zero || mark.Title.Length > TitleLimit))
            throw new ArgumentException(nameof(items));
        var target = Sidecar(path);
        if (marks.Length == 0)
        {
            if (File.Exists(target)) File.Delete(target);
            return;
        }
        LibraryPaths.EnsureMetaFolder(Path.GetDirectoryName(path)!);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Document(file, marks)));
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static void Forget(string path) => Maintain(() =>
    {
        var source = Sidecar(path);
        if (File.Exists(source)) File.Delete(source);
    });

    // Called after the file has moved. Its identity survives a rename and validates the old metadata.
    public static void Move(string before, string after) => Maintain(() =>
    {
        var source = Sidecar(before);
        var target = Sidecar(after);
        if (!File.Exists(source) || string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;
        var file = Identity.For(after);
        var items = Load(before, file);
        if (items.Length > 0) Write(after, file, items);
        File.Delete(source);
    });

    // A successful MOV remux produces a new file identity. A fallback leaves the MKV untouched.
    public static void Published(string source, string destination, bool keepOriginal, MediaFingerprint? expected = null) => Maintain(() =>
    {
        if (ReadDocument(source) is not { } doc) return;
        var same = string.Equals(source, destination, StringComparison.OrdinalIgnoreCase);
        // An in-place audio remux has already replaced the original at this point.
        if (expected is not null && doc.File.FileId is > 0
            && (doc.File.Volume != expected.Volume || doc.File.FileId != expected.FileId)) return;
        if (!same && !doc.File.Matches(Identity.For(source))) return;
        Write(destination, Identity.For(destination), doc.Items);
        if (!same && !keepOriginal) File.Delete(Sidecar(source));
    });

    private static void Maintain(Action action)
    {
        Gate.Wait();
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        {
            // Failure to update optional metadata must not turn a completed media operation into a failed one.
            System.Diagnostics.Trace.TraceWarning("Bookmark update failed: {0}", ex.Message);
        }
        finally { Gate.Release(); }
    }
}
