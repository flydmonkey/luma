using Luma.Core.Library;

namespace Luma.Core.Tests;

public sealed class LibraryOrganizationTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-organization-");
    private readonly LibraryCatalog _catalog = new(File.Delete);
    public void Dispose() => _folder.Delete(true);

    private string Clip(string name)
    {
        var path = Path.Combine(_folder.FullName, name);
        File.WriteAllText(path, name);
        return path;
    }

    private IReadOnlyList<LibraryItem> Items()
    {
        var rows = _catalog.List(_folder.FullName);
        LibraryOrganization.Attach(_folder.FullName, rows);
        return rows;
    }

    private void Edit(OrganizationEdit edit, params LibraryItem[] selection) =>
        LibraryOrganization.Update(_folder.FullName, selection.Select(item =>
            (item, MediaFingerprint.TryCapture(item.Path))).ToArray(), edit);

    [Fact]
    public void Batch_actions_preserve_omitted_fields_and_normalize_multilingual_tags()
    {
        Clip("one.mp4");
        Clip("two.mkv");
        var rows = Items();
        Edit(new(true, " Work ", TagEdit.Replace, "Project，#Review,  ＃review；演示"), rows[0]);
        Edit(new(false, "Home", TagEdit.Add, "Family"), rows[1]);
        Edit(new(TagMode: TagEdit.Add, Tags: "demo, project"), rows.ToArray());
        var updated = Items();
        var work = Assert.Single(updated, item => item.Organization.Favorite);
        Assert.Equal("Work", work.Organization.Category);
        Assert.Equal(new[] { "Project", "Review", "演示", "demo" }, work.Organization.Tags);
        Assert.Contains("#演示", work.OrganizationText);
        Assert.Contains("★", work.OrganizationText);
        var home = Assert.Single(updated, item => !item.Organization.Favorite);
        Assert.Equal("Home", home.Organization.Category);
        Assert.Equal(new[] { "Family", "demo", "project" }, home.Organization.Tags);
        Edit(new(TagMode: TagEdit.Remove, Tags: "PROJECT"), rows.ToArray());
        Assert.All(Items(), item => Assert.DoesNotContain(item.Organization.Tags, tag =>
            tag.Equals("project", StringComparison.OrdinalIgnoreCase)));
        Edit(new(false, "", TagEdit.Replace, ""), rows.ToArray());
        Assert.All(Items(), item => Assert.Empty(item.OrganizationText));
        Assert.False(File.Exists(Path.Combine(LibraryPaths.MetaFolder(_folder.FullName), "organization.json")));
    }

    [Fact]
    public void Search_and_filters_combine_before_paging_and_can_find_unclassified_files()
    {
        Clip("one.mp4");
        Clip("two.mkv");
        Clip("other.m4a");
        var rows = Items();
        Edit(new(true, "Meetings", TagEdit.Add, "Team Alpha"), rows[0]);
        Edit(new(false, "Meetings", TagEdit.Add, "Team Beta"), rows[1]);
        var updated = Items();
        var result = LibraryQuery.Apply(updated, "#team", null, LibrarySort.Name, new(true, "meetings", "team alpha"));
        Assert.Equal(rows[0].Path, Assert.Single(result).Path);
        Assert.Equal(2, LibraryQuery.Apply(updated, "MEETING", null, LibrarySort.Name).Count);
        Assert.Equal(rows[2].Path, Assert.Single(LibraryQuery.Apply(updated, "", null, LibrarySort.Newest,
            new(false, "", ""))).Path);
    }

    [Fact]
    public void Renaming_and_publishing_preserve_labels_without_reattaching_them_to_a_replacement()
    {
        var original = Clip("clip.mov.partial.mkv");
        Edit(new(true, "Review", TagEdit.Add, "source"), Assert.Single(Items()));
        var published = Clip("clip.mov");
        LibraryOrganization.Published(original, published, keepOriginal: true, MediaFingerprint.Capture(original));
        Assert.All(Items(), item => Assert.True(item.Organization.Favorite));
        var renamed = _catalog.Rename(published, "renamed");
        Assert.Equal("Review", Items().Single(item => item.Path == renamed).Organization.Category);
        File.Move(Clip("new-contents.mp4"), renamed, overwrite: true);
        Assert.Empty(Items().Single(item => item.Path == renamed).OrganizationText);
        _catalog.Delete(renamed);
        _catalog.Delete(original);
        Assert.False(File.Exists(Path.Combine(LibraryPaths.MetaFolder(_folder.FullName), "organization.json")));
    }

    [Fact]
    public void A_replaced_member_aborts_the_entire_batch_before_writing_the_index()
    {
        Clip("one.mp4");
        Clip("two.mp4");
        var rows = Items();
        var chosen = rows.Select(item => (item, MediaFingerprint.TryCapture(item.Path))).ToArray();
        File.Move(Clip("replacement.mp4"), rows[1].Path, overwrite: true);
        Assert.Throws<IOException>(() => LibraryOrganization.Update(_folder.FullName, chosen, new(true)));
        Assert.All(Items(), item => Assert.False(item.Organization.Favorite));
    }

    [Fact]
    public void A_corrupt_organization_index_does_not_hide_recordings_or_get_overwritten()
    {
        Clip("video.mp4");
        LibraryPaths.EnsureMetaFolder(_folder.FullName);
        var index = Path.Combine(LibraryPaths.MetaFolder(_folder.FullName), "organization.json");
        File.WriteAllText(index, "{");
        var row = Assert.Single(Items());
        Assert.Empty(row.OrganizationText);
        Assert.Throws<System.Text.Json.JsonException>(() => Edit(new(true), row));
        Assert.Equal("{", File.ReadAllText(index));
    }
}
