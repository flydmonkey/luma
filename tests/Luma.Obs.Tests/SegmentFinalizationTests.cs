using Luma.Core.Library;

namespace Luma.Obs.Tests;

public sealed class SegmentFinalizationTests
{
    [Fact]
    public async Task Invalid_segments_are_never_marked_complete_and_do_not_block_the_queue()
    {
        var folder = Directory.CreateTempSubdirectory("luma-segment-qa-");
        try
        {
            var empty = Path.Combine(folder.FullName, "empty.mp4");
            var invalid = Path.Combine(folder.FullName, "invalid.mp4");
            File.WriteAllBytes(empty, []);
            File.WriteAllText(invalid, "unreadable");
            var queue = new SegmentFinalization();
            queue.Queue(empty, TimeSpan.FromSeconds(5));
            queue.Queue(invalid, TimeSpan.FromSeconds(5));
            var result = await queue.DrainAsync();
            Assert.True(result.NeedsReview);
            Assert.False(result.MovFallback);
            Assert.False(queue.IsActive(empty));
            Assert.False(queue.IsActive(invalid));
            Assert.Equal(2, RecordingJournal.Pending(folder.FullName).Count);
            Assert.Equal("unreadable", File.ReadAllText(invalid));
        }
        finally { folder.Delete(true); }
    }
}
