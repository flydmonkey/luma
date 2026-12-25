namespace Luma.Core.Library;

public enum LibrarySort { Newest, Name, Largest }

public static class LibraryQuery
{
    // The catalog is already ordered newest first. Filtering never touches the filesystem.
    public static IReadOnlyList<LibraryItem> Apply(IReadOnlyList<LibraryItem> catalog, string search,
        DateOnly? since, LibrarySort sort, LibraryOrganizationFilter organization = default)
    {
        search = search.Trim();
        if (search.Length == 0 && since is null && sort == LibrarySort.Newest && organization == default) return catalog;
        var tagSearch = search.TrimStart('#', '＃');
        var matches = catalog.Where(item =>
            organization.Matches(item.Organization) &&
            (search.Length == 0 || Path.GetFileName(item.Path).Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Organization.Category.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Organization.Tags.Any(tag => tag.Contains(tagSearch, StringComparison.OrdinalIgnoreCase))) &&
            (since is null || (!item.Missing && DateOnly.FromDateTime(item.Created.LocalDateTime) >= since)));
        return (sort switch
        {
            LibrarySort.Name => matches.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            LibrarySort.Largest => matches.OrderByDescending(item => item.SizeBytes),
            _ => matches
        }).ToArray();
    }
}
