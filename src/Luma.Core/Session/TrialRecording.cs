using Luma.Core.Library;

namespace Luma.Core.Session;

/// <summary>A short take is kept outside the desktop and LAN catalog until explicitly saved.</summary>
public sealed class TrialRecording
{
    public static readonly TimeSpan Length = TimeSpan.FromSeconds(5);
    public RecordingRequest Request { get; }
    public string Folder { get; }
    private readonly string _destination;
    private MediaFingerprint? _version;
    private string? _source;

    public TrialRecording(RecordingRequest original)
    {
        _destination = Path.GetFullPath(original.OutputPath);
        var directory = Path.GetDirectoryName(_destination)!;
        Folder = Path.Combine(LibraryPaths.MetaFolder(directory), "trials");
        Request = original with
        {
            OutputPath = Path.Combine(Folder, Guid.NewGuid().ToString("N") + Path.GetExtension(_destination)),
            SegmentMinutes = 0, SegmentMaxMegabytes = 0
        };
    }

    public void Open(string result)
    {
        var path = Path.GetFullPath(result);
        if (!string.Equals(path, Request.OutputPath, StringComparison.OrdinalIgnoreCase) &&
            !(Request.OutputPath.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) &&
              string.Equals(path, Request.OutputPath + ".partial.mkv", StringComparison.OrdinalIgnoreCase)))
            throw new IOException(Localization.CoreText.T("stop.invalid"));
        _version = MediaFingerprint.Capture(path);
        _source = path;
    }

    public string? Finish(bool keep)
    {
        var path = _source ?? throw new InvalidOperationException();
        _version!.Verify(path);
        string? destination = null;
        if (keep)
        {
            var suffix = path[Request.OutputPath.Length..];
            var stem = Path.Combine(Path.GetDirectoryName(_destination)!,
                Path.GetFileNameWithoutExtension(_destination) + "-trial");
            for (var i = 0; ; i++)
            {
                var file = stem + (i == 0 ? "" : $"-{i}") + Path.GetExtension(_destination);
                if (Path.Exists(file) || Path.Exists(file + ".partial.mkv")) continue;
                destination = file + suffix;
                File.Move(path, destination);
                RecordingJournal.Move(path, destination);
                RecordingBookmarks.Move(path, destination);
                break;
            }
        }
        else
        {
            File.Delete(path);
            RecordingJournal.Complete(path);
            RecordingBookmarks.Forget(path);
        }

        _source = null;
        foreach (var candidate in new[] { Request.OutputPath, path }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { File.Delete(LibraryPaths.PosterFor(candidate)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return destination;
    }
}
