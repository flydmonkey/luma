using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class MediaJobHistoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("luma-job-history-").FullName;
    private string PathFor(string name) => Path.Combine(_folder, name);
    private string History => PathFor("history.json");
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Failed_job_retains_its_request_across_restart_and_retries_with_a_new_id()
    {
        var request = new MediaJobRequest("trim", [PathFor("take.mp4")],
            Start: TimeSpan.FromSeconds(3), End: TimeSpan.FromSeconds(12), Remote: true);
        string id;
        using (var queue = new MediaJobQueue(historyPath: History))
        {
            queue.Executor = (_, _, _) => throw new IOException("test failure");
            var failed = await queue.Enqueue(request).Completion.WaitAsync(_timeout);
            Assert.True(failed.CanRetry);
            id = failed.Id;
        }
        using var restored = new MediaJobQueue(historyPath: History);
        var previous = Assert.Single(restored.Recent());
        Assert.Equal("test failure", previous.Error);
        Assert.Equal("take.mp4", previous.FileName);
        Assert.True(previous.Remote);
        MediaJobRequest? executed = null;
        restored.Executor = (job, _, _) => { executed = job; return Task.FromResult("new.mp4"); };
        var result = await restored.Retry(id, remoteOnly: true).Completion.WaitAsync(_timeout);
        Assert.NotEqual(id, result.Id);
        Assert.Equal("done", result.Status);
        Assert.False(result.CanRetry);
        Assert.Equal(request.Start, executed?.Start);
        Assert.Equal(request.End, executed?.End);
        Assert.Equal(request.Sources, executed?.Sources);
        Assert.Throws<InvalidOperationException>(() => restored.Retry(result.Id));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public async Task Interrupted_jobs_are_reported_without_starting_or_becoming_remotely_retryable()
    {
        using var queue = new MediaJobQueue(historyPath: History);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Executor = (_, token, _) => release.Task.WaitAsync(token);
        var running = queue.Enqueue(new MediaJobRequest("repair", [PathFor("one.mp4")]));
        var waiting = queue.Enqueue(new MediaJobRequest("music", [PathFor("two.mp4"), PathFor("test.wav")], Gain: .3));
        using var restored = new MediaJobQueue(historyPath: History);
        Assert.Empty(restored.Active());
        Assert.Equal(2, restored.Recent().Count);
        Assert.All(restored.Recent(), job => { Assert.Equal("error", job.Status); Assert.True(job.CanRetry); });
        restored.Executor = (_, _, _) => throw new InvalidOperationException("should never be invoked");
        Assert.Throws<InvalidOperationException>(() => restored.Retry(waiting.Id, remoteOnly: true));
        Assert.True(queue.Cancel(waiting.Id));
        release.SetResult("out.mp4");
        await running.Completion.WaitAsync(_timeout);
        using var final = new MediaJobQueue(historyPath: History);
        Assert.True(final.Find(waiting.Id)?.CanRetry);
        Assert.Equal("cancelled", final.Find(waiting.Id)?.Status);
        Assert.Equal("done", final.Find(running.Id)?.Status);
    }

    [Fact]
    public async Task A_replacement_rejects_an_external_swap_at_admission_start_and_retry()
    {
        var path = PathFor("take.mp4");
        File.WriteAllText(path, "old");
        var request = new MediaJobRequest("compress", [path], Replace: true, ExpectedSource: MediaFingerprint.Capture(path));
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var queue = new MediaJobQueue(historyPath: History))
        {
            queue.Executor = (_, _, _) => Task.FromResult("must not start");
            var first = queue.Enqueue("repair", [PathFor("other.mp4")], (token, _) => release.Task.WaitAsync(token));
            var waiting = queue.Enqueue(request);
            File.Move(path, PathFor("old.mp4"));
            File.WriteAllText(path, "new");
            File.SetLastWriteTimeUtc(path, new DateTime(request.ExpectedSource!.LastWriteTicks, DateTimeKind.Utc));
            Assert.Throws<IOException>(() => queue.Enqueue(request));
            release.SetResult("completed.mp4");
            await first.Completion.WaitAsync(_timeout);
            Assert.Equal("error", (await waiting.Completion.WaitAsync(_timeout)).Status);
        }
        using var restored = new MediaJobQueue(historyPath: History);
        restored.Executor = (_, _, _) => Task.FromResult("must not start");
        var previous = restored.Recent().Single(job => job.ReplacesSource);
        Assert.Throws<IOException>(() => restored.Retry(previous.Id));
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public async Task Malformed_or_locked_history_does_not_block_execution()
    {
        File.WriteAllText(History, "not JSON");
        using var queue = new MediaJobQueue(historyPath: History);
        Assert.Empty(queue.Recent());
        using var handle = File.Open(History, FileMode.Open, FileAccess.Read, FileShare.None);
        var ticket = queue.Enqueue("repair", [PathFor("take.mp4")], (_, _) => Task.FromResult("success"));
        Assert.Equal("done", (await ticket.Completion.WaitAsync(_timeout)).Status);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
