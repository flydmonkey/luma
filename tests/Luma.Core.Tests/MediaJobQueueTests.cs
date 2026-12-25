using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class MediaJobQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Exit_drains_accepted_work_and_rejects_new_jobs()
    {
        using var queue = new MediaJobQueue();
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = queue.Enqueue("compress", ["one.mp4"], (_, _) => release.Task);
        var pending = queue.Enqueue("trim", ["two.mp4"], Done);
        var drain = queue.DrainAsync();
        Assert.False(drain.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue("repair", ["three.mp4"], Done));
        release.SetResult("one.min.mp4");
        await drain.WaitAsync(Timeout);
        Assert.Equal("done", (await running.Completion).Status);
        Assert.Equal("done", (await pending.Completion).Status);
    }

    [Fact]
    public async Task Queued_job_can_be_cancelled_before_start_and_frees_capacity()
    {
        using var queue = new MediaJobQueue(capacity: 2);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = queue.Enqueue("compress", ["one.mp4"], (token, _) => release.Task.WaitAsync(token));
        var queued = queue.Enqueue("trim", ["two.mp4"], (_, _) => throw new Exception("must not run"));
        Assert.Equal("running", queue.Find(running.Id)!.Status);
        Assert.Equal("queued", queue.Find(queued.Id)!.Status);
        Assert.Throws<MediaQueueFullException>(() => queue.Enqueue("trim", ["three.mp4"], Done));
        Assert.True(queue.Cancel(queued.Id));
        Assert.Equal("cancelled", (await queued.Completion.WaitAsync(Timeout)).Status);
        Assert.False(queue.IsBusy("two.mp4"));
        var next = queue.Enqueue("trim", ["three.mp4"], Done);
        release.SetResult("one.min.mp4");
        Assert.Equal("done", (await next.Completion.WaitAsync(Timeout)).Status);
        Assert.Empty(queue.Active());
    }

    [Fact]
    public async Task Cancelling_a_running_job_waits_for_worker_cleanup_before_advancing()
    {
        using var queue = new MediaJobQueue();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = queue.Enqueue("compress", ["one.mp4"], async (token, _) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
                return "unexpected";
            }
            finally { await cleanup.Task.WaitAsync(Timeout); }
        });
        await started.Task.WaitAsync(Timeout);
        var next = queue.Enqueue("repair", ["two.mp4"], Done);
        Assert.True(queue.Cancel(running.Id));
        Assert.Equal("queued", queue.Find(next.Id)!.Status);
        cleanup.SetResult();
        Assert.Equal("cancelled", (await running.Completion.WaitAsync(Timeout)).Status);
        Assert.Equal("done", (await next.Completion.WaitAsync(Timeout)).Status);
        Assert.False(queue.Cancel(running.Id));
    }

    [Fact]
    public async Task Parallel_jobs_cannot_overlap_any_merge_input_but_can_use_unrelated_files()
    {
        using var queue = new MediaJobQueue(concurrency: 2);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue("merge", ["one.mp4", "two.mp4"], (token, _) => release.Task.WaitAsync(token));
        var blocked = queue.Enqueue("trim", [@".\TWO.mp4"], Done);
        var independent = queue.Enqueue("repair", ["three.mp4"], Done);
        Assert.Equal("done", (await independent.Completion.WaitAsync(Timeout)).Status);
        Assert.True(queue.IsBusy("TWO.mp4"));
        Assert.Equal("queued", queue.Find(blocked.Id)!.Status);
        release.SetResult("combined.mp4");
        Assert.Equal("done", (await blocked.Completion.WaitAsync(Timeout)).Status);
        Assert.False(queue.IsBusy("two.mp4"));
    }

    [Fact]
    public async Task Errors_do_not_block_subsequent_work_and_history_is_bounded()
    {
        using var queue = new MediaJobQueue(historyLimit: 2);
        var failed = queue.Enqueue("compress", ["one.mp4"], (_, _) => throw new IOException("failed"));
        var result = await failed.Completion.WaitAsync(Timeout);
        Assert.Equal("error", result.Status);
        Assert.Equal("failed", result.Error);
        var first = queue.Enqueue("repair", ["one.mp4"], Done);
        var second = queue.Enqueue("trim", ["one.mp4"], Done);
        await second.Completion.WaitAsync(Timeout);
        Assert.Null(queue.Find(failed.Id));
        Assert.Equal([second.Id, first.Id], queue.Recent().Select(job => job.Id));
    }

    [Fact]
    public async Task Lan_status_includes_progress_without_disclosing_input_paths()
    {
        using var queue = new MediaJobQueue();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticket = queue.Enqueue("compress", [@"C:\private\take.mp4"], (token, progress) =>
        {
            progress.Report(0.5);
            progress.Report(0.3);
            progress.Report(double.NaN);
            reached.SetResult();
            return release.Task.WaitAsync(token);
        });
        await reached.Task.WaitAsync(Timeout);
        var active = Assert.Single(queue.Active());
        Assert.Equal("take.mp4", active.FileName);
        var json = LanControlApi.Ok(active);
        Assert.DoesNotContain("private", json);
        using var response = JsonDocument.Parse(json);
        var data = response.RootElement.GetProperty("data");
        Assert.Equal(0.5, data.GetProperty("progress").GetDouble());
        Assert.True(data.GetProperty("remainingSeconds").GetDouble() >= 0);
        release.SetResult("take.min.mp4");
        var done = await ticket.Completion.WaitAsync(Timeout);
        Assert.Equal(1d, done.Progress);
        Assert.Equal(0d, done.RemainingSeconds);
        Assert.Equal("take.min.mp4", done.Result);
    }

    [Fact]
    public void Lan_mutations_protect_queued_inputs_and_active_recording_destinations()
    {
        using var queue = new MediaJobQueue();
        var folder = Directory.CreateTempSubdirectory("luma-");
        try
        {
            var path = Path.Combine(folder.FullName, "take.mov");
            File.WriteAllText(path, "saved");
            var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Enqueue("merge", ["other.mp4", path], (token, _) => waiting.Task.WaitAsync(token));
            Assert.Throws<MediaFileBusyException>(() => LanControlApi.Rename(folder.FullName, "take", "renamed", queue.IsBusy));
            Assert.Throws<MediaFileBusyException>(() => LanControlApi.Delete(folder.FullName, "take", true, queue.IsBusy));
            Assert.Throws<MediaFileBusyException>(() => LanControlApi.Rename(folder.FullName, "take", "live",
                candidate => candidate == Path.Combine(folder.FullName, "live.mov")));
            Assert.Equal("saved", File.ReadAllText(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Disposal_cancels_pending_and_running_work_and_prevents_new_submissions()
    {
        using var queue = new MediaJobQueue();
        var running = queue.Enqueue("compress", ["one.mp4"], async (token, _) =>
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return "unexpected";
        });
        var queued = queue.Enqueue("repair", ["two.mp4"], Done);
        queue.Dispose();
        Assert.Equal("cancelled", (await running.Completion.WaitAsync(Timeout)).Status);
        Assert.Equal("cancelled", (await queued.Completion.WaitAsync(Timeout)).Status);
        Assert.Throws<ObjectDisposedException>(() => queue.Enqueue("trim", ["one.mp4"], Done));
    }

    private static Task<string> Done(CancellationToken token, IProgress<double> progress) => Task.FromResult("output.mp4");
}
