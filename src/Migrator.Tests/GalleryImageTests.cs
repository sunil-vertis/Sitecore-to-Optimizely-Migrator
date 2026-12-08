using Microsoft.Data.Sqlite;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Sitecore Image Galleries (Custom Gallery / Gallery Folder / Gallery Image) → CMS folders and
/// SitecoreGalleryImage blocks. ImageLink is a media link, so it becomes the DAM file (Media), not an external URL.
/// </summary>
public sealed class GalleryImageTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private const string Container = "galleries";
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();
    private readonly SitecoreItemDto _photo;
    private readonly Guid _servicePage = Guid.NewGuid();

    public GalleryImageTests()
    {
        _photo = _sitecore.AddMedia("/sitecore/media library/Images/MEDI_IMAGE/MEDI 3_IMAGE GALLERY/SMALL/it-services");

        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Service landing pages", "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Service landing pages/IT Services", "Gallery Image", ImageTemplate, new()
        {
            ["Title"] = "IT services",
            ["Description"] = "Improve the way you work.",
            ["ImageLink"] = $"""<link linktype="media" title="Ricoh image" target="" id="{_photo.Id.ToString("B").ToUpperInvariant()}" />""",
            ["TextLink"] = $"""<link linktype="internal" text="Read more" id="{_servicePage.ToString("B").ToUpperInvariant()}" url="/Ricoh/RA/home/services/it-services" />""",
            ["Featured"] = "1"
        });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync() =>
        new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = Container },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    [Fact]
    public async Task Gallery_folders_are_mirrored_and_images_become_blocks_with_the_DAM_file_as_Media()
    {
        var r = await RunAsync();

        Assert.DoesNotContain(r.Items, i => i.Status is MigrationItemStatus.Failed or MigrationItemStatus.Skipped);
        var gallery = _cms.Created.Single(c => c.DisplayName == "Image Galleries");
        var folder = _cms.Created.Single(c => c.DisplayName == "Service landing pages");
        Assert.True(gallery.IsFolder);
        Assert.True(folder.IsFolder);
        Assert.Equal(Container, gallery.Container);
        Assert.Equal($"cms{_cms.Created.IndexOf(gallery) + 1}", folder.Container);

        var block = _cms.Created.Single(c => c.ContentType == "SitecoreGalleryImage");
        Assert.Equal($"cms{_cms.Created.IndexOf(folder) + 1}", block.Container);
        Assert.Equal("IT services", block.Properties["title"]);
        Assert.Equal("Improve the way you work.", block.Properties["description"]);
        Assert.Equal(true, block.Properties["featured"]);
        var asset = Assert.Single(_dam.AssetsWithGuid(_photo.Id));
        Assert.Equal($"graph://cmp/cmp_PublicRawFileAsset/{asset.Id}", block.Properties["imageLink"]);
        // The linked page is not in Sitecore, so the text link points at the site home.
        Assert.Equal("/", block.Properties["textLink"]);
    }

    [Fact]
    public async Task Text_link_points_to_the_migrated_page()
    {
        _sitecore.Items.Add(new SitecoreItemDto(
            _servicePage, "/sitecore/content/Ricoh/RA/home/services/it-services", "it-services", "IT Services",
            Guid.NewGuid(), "Page", "en", new Dictionary<string, SitecoreFieldValue>(), []));
        using (var store = new IdMapStore(_dbPath))
            store.Upsert(new IdMapEntry
            {
                SitecoreItemId = _servicePage, OptimizelyKey = "page123", ContentType = "MvpServicePage",
                SourcePath = "/x", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });

        await RunAsync();

        Assert.Equal("cms://content/page123", _cms.Created.Single(c => c.ContentType == "SitecoreGalleryImage").Properties["textLink"]);
    }
}
