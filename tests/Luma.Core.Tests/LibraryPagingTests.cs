using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class LibraryPagingTests
{
    [Fact]
    public void Paging_slices_only_after_global_search_and_sort_and_clamps_when_the_last_file_disappears()
    {
        var catalog = Enumerable.Range(0, 5001).Select(i => new LibraryItem
        {
            Id = i.ToString(), Path = $"video-{i:D4}.mp4", Name = $"video-{i:D4}",
            Created = DateTimeOffset.UtcNow, Duration = TimeSpan.Zero, SizeBytes = i
        }).ToArray();
        var matches = LibraryQuery.Apply(catalog, "video-0", null, LibrarySort.Largest);
        var page = LibraryPageSlice.Create(matches, 2);
        Assert.Equal(1000, page.Total);
        Assert.Equal(20, page.Count);
        Assert.Equal(50, page.Items.Count);
        Assert.Equal(899, page.Items[0].SizeBytes);
        Assert.Single(LibraryPageSlice.Create(catalog, int.MaxValue).Items);
        Assert.Equal(99, LibraryPageSlice.Create(catalog[..^1], 100).Index);
        Assert.Empty(LibraryPageSlice.Create([], -1).Items);
        Assert.Equal(catalog, Enumerable.Range(0, 101).SelectMany(i => LibraryPageSlice.Create(catalog, i).Items));
    }
}
