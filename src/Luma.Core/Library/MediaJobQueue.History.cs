using System.Diagnostics;
using System.Text.Json;

namespace Luma.Core.Library;

public sealed partial class MediaJobQueue
{
    private sealed record SavedJob(MediaJobView View, string? Source, MediaJobRequest? Request);
    private readonly string? _historyPath;
    private readonly Dictionary<string, MediaJobRequest> _requests = new(StringComparer.Ordinal);

    private void RestoreHistory()
    {
        if (_historyPath is null || !File.Exists(_historyPath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedJob[]>(File.ReadAllText(_historyPath)) ?? [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in saved.TakeLast(_historyLimit))
            {
                if (entry?.View is not { } view || string.IsNullOrWhiteSpace(view.Id) || !seen.Add(view.Id)
                    || string.IsNullOrWhiteSpace(entry.Source) || !Path.IsPathFullyQualified(entry.Source)
                    || view.Status is not ("queued" or "running" or "done" or "error" or "cancelled")) continue;

                // Never resume automatically. In particular, a replacement needs explicit user action.
                var interrupted = view.Status is "queued" or "running";
                var request = entry.Request;
                if (request is null || request.Kind != view.Kind || request.Sources is not { Length: > 0 }
                    || request.Sources[0] != entry.Source || request.Sources.Any(path => string.IsNullOrEmpty(path)
                        || !Path.IsPathFullyQualified(path)) || !ValidRequest(request))
                    request = null;
                if (request is not null) _requests[view.Id] = request;
                _history.Enqueue(view with
                {
                    SourcePath = entry.Source, FileName = Path.GetFileName(entry.Source),
                    Status = interrupted ? "error" : view.Status,
                    Error = interrupted ? Localization.CoreText.T("job.interrupted") : view.Error,
                    RemainingSeconds = interrupted ? null : view.RemainingSeconds,
                    Remote = request?.Remote == true, ReplacesSource = request?.Replace == true,
                    CanRetry = request is not null && view.Status != "done"
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Trace.TraceWarning("Unable to load media job history: {0}", ex.Message);
        }
    }

    // Under the scheduler lock, once per admission or completion, never on progress callbacks.
    private void SaveHistory()
    {
        if (_historyPath is null) return;
        var temporary = $"{_historyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var entries = _history.Concat(_active.Select(job => job.View))
                .Select(view => new SavedJob(view, view.SourcePath, _requests.GetValueOrDefault(view.Id)));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_historyPath))!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(entries));
            File.Move(temporary, _historyPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            Trace.TraceWarning("Unable to save media job history: {0}", ex.Message);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }
}
