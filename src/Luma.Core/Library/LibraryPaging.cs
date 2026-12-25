namespace Luma.Core.Library;

public sealed record LibraryPageSlice(IReadOnlyList<LibraryItem> Items, int Index, int Count, int Total)
{
    public const int PageSize = 50;

    public static LibraryPageSlice Create(IReadOnlyList<LibraryItem> matches, int requested)
    {
        var pages = matches.Count == 0 ? 0 : (matches.Count - 1) / PageSize + 1;
        var index = Math.Clamp(requested, 0, Math.Max(0, pages - 1));
        var start = index * PageSize;
        var items = new LibraryItem[Math.Min(PageSize, matches.Count - start)];
        for (var i = 0; i < items.Length; i++) items[i] = matches[start + i];
        return new(items, index, pages, matches.Count);
    }
}
