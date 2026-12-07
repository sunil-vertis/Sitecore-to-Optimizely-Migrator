using Migrator.Core.Migration;
using Xunit;

namespace Migrator.Tests;

public class DamFolderResolverTests
{
    [Theory]
    [InlineData("/sitecore/media library/RA/Files/PDFs/Brochure", "RA/Files/PDFs")]
    [InlineData("/sitecore/media library/ALL REGIONAL/Files/PDF/Products_Brochure/Commercial_Industrial_Printers/Cut_Sheet/RICOH_Pro_8300s_Brochure",
                "ALL REGIONAL/Files/PDF/Products_Brochure/Commercial_Industrial_Printers/Cut_Sheet")]
    [InlineData("/Sitecore/Media Library/RA/Images/ABOUT RICOH/logo", "RA/Images/ABOUT RICOH")]
    [InlineData("/sitecore/media library/RA//Images/ logo", "RA/Images")]
    [InlineData("/sitecore/media library/logo", "")]
    [InlineData("/sitecore/media library", "")]
    [InlineData("/sitecore/content/Home/logo", "")]
    [InlineData("(media:1234)", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Folder_path_is_the_media_library_path_without_the_item(string? sitecorePath, string expected)
    {
        Assert.Equal(expected, DamFolderResolver.DisplayPathFor(sitecorePath));
    }

    [Fact]
    public async Task Creates_each_missing_folder_once_under_the_root()
    {
        var dam = new FakeDam();
        var resolver = new DamFolderResolver(dam, FakeDam.RootFolderId);

        var a = await resolver.EnsureFolderForItemAsync("/sitecore/media library/RA/Files/PDFs/one");
        var b = await resolver.EnsureFolderForItemAsync("/sitecore/media library/RA/Files/PDFs/two");
        var c = await resolver.EnsureFolderForItemAsync("/sitecore/media library/RA/Images/three");

        Assert.Equal(a, b);
        Assert.Equal("Sitecore Migration/RA/Files/PDFs", dam.PathOf(a));
        Assert.Equal("Sitecore Migration/RA/Images", dam.PathOf(c));
        Assert.Equal(4, dam.FoldersCreated); // RA, Files, PDFs, Images
        Assert.Equal(4, resolver.CreatedCount);
    }

    [Fact]
    public async Task Reuses_existing_folders_ignoring_case_and_spaces()
    {
        var dam = new FakeDam();
        var ra = dam.AddFolder("ra", FakeDam.RootFolderId);
        var files = dam.AddFolder(" Files ", ra.Id);

        var folder = await new DamFolderResolver(dam, FakeDam.RootFolderId)
            .EnsureFolderForItemAsync("/sitecore/media library/RA/FILES/item");

        Assert.Equal(files.Id, folder);
        Assert.Equal(0, dam.FoldersCreated);
    }

    [Fact]
    public async Task A_new_run_finds_folders_made_by_an_earlier_run()
    {
        var dam = new FakeDam();
        var first = await new DamFolderResolver(dam, FakeDam.RootFolderId).EnsureFolderForItemAsync("/sitecore/media library/RA/Files/x");
        var second = await new DamFolderResolver(dam, FakeDam.RootFolderId).EnsureFolderForItemAsync("/sitecore/media library/RA/Files/y");

        Assert.Equal(first, second);
        Assert.Equal(2, dam.FoldersCreated);
    }

    [Fact]
    public async Task Concurrent_requests_do_not_create_duplicate_folders()
    {
        var dam = new FakeDam();
        var resolver = new DamFolderResolver(dam, FakeDam.RootFolderId);

        var ids = await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
            resolver.EnsureFolderForItemAsync($"/sitecore/media library/RA/Files/PDFs/item{i}")));

        Assert.Single(ids.Distinct());
        Assert.Equal(3, dam.FoldersCreated);
        Assert.Equal(3, dam.Folders.Count - 1);
    }

    [Fact]
    public async Task Items_outside_the_media_library_go_into_the_root_folder()
    {
        var dam = new FakeDam();
        var folder = await new DamFolderResolver(dam, FakeDam.RootFolderId).EnsureFolderForItemAsync("(media:abc)");

        Assert.Equal(FakeDam.RootFolderId, folder);
        Assert.Equal(0, dam.FoldersCreated);
    }

    [Fact]
    public async Task Without_a_root_folder_the_tree_starts_at_the_library_root()
    {
        var dam = new FakeDam();
        var folder = await new DamFolderResolver(dam, null).EnsureFolderForItemAsync("/sitecore/media library/RA/x");

        var created = dam.Folders.Single(f => f.Id == folder);
        Assert.Equal("RA", created.Name);
        Assert.Null(created.ParentFolderId);
    }
}
