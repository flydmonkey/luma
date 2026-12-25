using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Luma.Core.Library;

public sealed record MediaJobView(string Id, string Kind, string Status, string? Result, string? Error,
    double? Progress, double? RemainingSeconds, [property: JsonIgnore] string FileName,
    [property: JsonIgnore] string? SourcePath = null, bool CanRetry = false,
    [property: JsonIgnore] bool Remote = false, [property: JsonIgnore] bool ReplacesSource = false);

public sealed record MediaJobRequest(string Kind, string[] Sources, bool Replace = false, TimeSpan? Start = null,
    TimeSpan? End = null, string? Caption = null, double Gain = 0.4, bool Remote = false,
    MediaFingerprint? ExpectedSource = null);

public sealed record MediaJobTicket(string Id, Task<MediaJobView> Completion);

public sealed class MediaQueueFullException() : InvalidOperationException("后期任务队列已满，请稍后再试。");

/// <summary>Shared by the desktop and LAN server. Capacity includes running jobs.</summary>
public sealed partial class MediaJobQueue : IDisposable
{
    private readonly object _gate = new();
    private readonly int _concurrency;
    private readonly int _capacity;
    private readonly int _historyLimit;
    private readonly List<Job> _active = [];
    private readonly Queue<MediaJobView> _history = new();
    private bool _disposed;
    private bool _draining;

    public event Action? Changed;
    public Func<MediaJobRequest, CancellationToken, IProgress<double>, Task<string>>? Executor { get; set; }

    public MediaJobQueue(int concurrency = 1, int capacity = 32, int historyLimit = 100, string? historyPath = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, concurrency);
        ArgumentOutOfRangeException.ThrowIfLessThan(historyLimit, 1);
        _concurrency = concurrency;
        _capacity = capacity;
        _historyLimit = historyLimit;
        _historyPath = historyPath;
        RestoreHistory();
    }

    public MediaJobTicket Enqueue(string kind, IEnumerable<string> sources,
        Func<CancellationToken, IProgress<double>, Task<string>> work, MediaJobRequest? request = null)
    {
        var paths = sources.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) throw new ArgumentException("请选择文件。", nameof(sources));
        if (request is not null)
        {
            request = request with { Kind = kind, Sources = paths };
            if (!ValidRequest(request)) throw new InvalidOperationException("无法执行此后期任务，请重新选择文件。");
            request.ExpectedSource?.Verify(paths[0]);
        }
        Job job;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_draining) throw new InvalidOperationException("Luma is exiting.");
            if (_active.Count >= _capacity) throw new MediaQueueFullException();
            job = new Job(kind, paths, work, request);
            if (request is not null) _requests.Add(job.View.Id, request);
            _active.Add(job);
            Schedule();
            SaveHistory();
        }
        Notify();
        return new MediaJobTicket(job.View.Id, job.Completion.Task);
    }

    private static bool ValidRequest(MediaJobRequest request) =>
        (!request.Replace || request is { Kind: "compress", ExpectedSource: not null }) &&
        (!request.Remote || request is { Replace: false, Sources.Length: 1, Kind: "repair" or "compress" or "trim" });

    public MediaJobTicket Retry(string id, bool remoteOnly = false)
    {
        MediaJobRequest request;
        lock (_gate)
        {
            if (!_requests.TryGetValue(id, out var stored) || (remoteOnly && !stored.Remote)
                || !_history.Any(view => view.Id == id && view.CanRetry))
                throw new InvalidOperationException("该任务无法重试。");
            request = stored;
        }
        return Enqueue(request);
    }

    public MediaJobTicket Enqueue(MediaJobRequest request)
    {
        var execute = Executor ?? throw new InvalidOperationException("后期任务还不可用。");
        var copy = request with { Sources = request.Sources.Select(Path.GetFullPath).ToArray() };
        return Enqueue(copy.Kind, copy.Sources, (token, progress) => execute(copy, token, progress), copy);
    }

    public IReadOnlyList<MediaJobView> Active()
    {
        lock (_gate) return _active.Select(job => job.View).ToArray();
    }

    /// <summary>Close admission atomically, leaving existing jobs runnable and cancellable.</summary>
    public Task DrainAsync()
    {
        lock (_gate)
        {
            _draining = true;
            return Task.WhenAll(_active.Select(job => job.Completion.Task));
        }
    }

    public IReadOnlyList<MediaJobView> Recent()
    {
        lock (_gate) return _history.Reverse().ToArray();
    }

    public MediaJobView? Find(string id)
    {
        lock (_gate) return _active.Find(job => job.View.Id == id)?.View
            ?? _history.FirstOrDefault(view => view.Id == id);
    }

    public bool IsBusy(string path)
    {
        var fullPath = Path.GetFullPath(path);
        lock (_gate) return _active.Any(job => job.Paths.Contains(fullPath, StringComparer.OrdinalIgnoreCase));
    }

    public bool Cancel(string id)
    {
        Job? job;
        lock (_gate)
        {
            job = _active.Find(item => item.View.Id == id);
            if (job is null) return false;
            if (job.View.Status == "queued")
            {
                Finish(job, "cancelled");
                job = null;
            }
        }

        // Never execute external cancellation handlers under the scheduler lock.
        if (job is not null)
        {
            try { job.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* already completed */ }
        }
        else Notify();
        return true;
    }

    // Called with _gate held. An older waiting merge has priority over a newer job
    // on any of its inputs, even if the merge is still waiting on another input.
    private void Schedule()
    {
        if (_disposed) return;
        var running = _active.Count(job => job.View.Status == "running");
        if (running >= _concurrency) return;
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in _active)
        {
            var blocked = reserved.Overlaps(job.Paths);
            reserved.UnionWith(job.Paths);
            if (job.View.Status != "queued" || blocked) continue;
            job.View = job.View with { Status = "running" };
            _ = Task.Run(() => ExecuteAsync(job));
            if (++running >= _concurrency) break;
        }
    }

    private async Task ExecuteAsync(Job job)
    {
        var token = job.Cancellation.Token;
        var started = Stopwatch.GetTimestamp();
        var progress = new JobProgress(value =>
        {
            if (!double.IsFinite(value)) return;
            value = Math.Clamp(value, 0, 1);
            lock (_gate)
            {
                if (job.View.Status != "running" || value <= job.View.Progress) return;
                var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                job.View = job.View with
                {
                    Progress = value,
                    RemainingSeconds = value > 0 ? seconds * (1 - value) / value : null
                };
            }
            Notify();
        });
        try
        {
            token.ThrowIfCancellationRequested();
            job.Request?.ExpectedSource?.Verify(job.Paths[0]);
            var result = await job.Work(token, progress).ConfigureAwait(false);
            lock (_gate) Finish(job, "done", result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_gate) Finish(job, "cancelled");
        }
        catch (Exception ex)
        {
            lock (_gate) Finish(job, "error", error: ex.Message);
        }
        Notify();
    }

    private void Finish(Job job, string status, string? result = null, string? error = null)
    {
        _active.Remove(job);
        job.View = job.View with
        {
            Status = status, Result = result, Error = error,
            CanRetry = job.Request is not null && status is "error" or "cancelled",
            Progress = status == "done" ? 1 : job.View.Progress,
            RemainingSeconds = status == "done" ? 0 : null
        };
        _history.Enqueue(job.View);
        if (_history.Count > _historyLimit) _requests.Remove(_history.Dequeue().Id);
        job.Cancellation.Dispose();
        Schedule();
        SaveHistory();
        job.Completion.SetResult(job.View);
    }

    private void Notify()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Trace.TraceWarning("Media job observer: {0}", ex.Message); }
    }

    public void Dispose()
    {
        string[] ids;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ids = _active.Select(job => job.View.Id).ToArray();
        }
        foreach (var id in ids) Cancel(id);
    }

    private sealed class JobProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class Job(string kind, string[] paths, Func<CancellationToken, IProgress<double>, Task<string>> work,
        MediaJobRequest? request)
    {
        public MediaJobRequest? Request { get; } = request;
        public string[] Paths { get; } = paths;
        public Func<CancellationToken, IProgress<double>, Task<string>> Work { get; } = work;
        public TaskCompletionSource<MediaJobView> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cancellation { get; } = new();
        public MediaJobView View { get; set; } = new(Guid.NewGuid().ToString("N")[..12], kind, "queued", null, null,
            null, null, Path.GetFileName(paths[0]), paths[0], Remote: request?.Remote == true,
            ReplacesSource: request?.Replace == true);
    }
}
