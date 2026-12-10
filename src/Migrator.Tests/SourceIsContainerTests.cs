using Microsoft.Data.Sqlite;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// "Container is this page": the container key is the CMS page for the Sitecore path item (it already exists),
/// so the item is not created again inside it, and all sub-levels go under it.
/// </summary>
public sealed class SourceIsContainerTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();
    private readonly SitecoreItemDto _root;

    public SourceIsContainerTests()
    {
        _root = _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Services", "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Services/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(bool sourceIsContainer, bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, SourceIsContainer = sourceIsContainer, OptimizelyTargetContainerKey = "aboutPage" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = dryRun
        });

    [Fact]
    public async Task Path_item_is_not_created_again_and_all_levels_go_under_the_container()
    {
        var r = await RunAsync(sourceIsContainer: true);

        Assert.DoesNotContain(_cms.Created, c => c.DisplayName == "Image Galleries");
        var services = Assert.Single(_cms.Created, c => c.DisplayName == "Services");
        Assert.Equal("aboutPage", services.Container);
        var image = Assert.Single(_cms.Created, c => c.DisplayName == "IT Services");
        Assert.Equal($"cms{_cms.Created.IndexOf(services) + 1}", image.Container);
        Assert.Equal("aboutPage", Assert.Single(r.Items, i => i.SitecorePath == Root).OptimizelyKey);
        using var idMap = new IdMapStore(_dbPath);
        Assert.Equal("aboutPage", idMap.GetOptimizelyKey(_root.Id));
    }

    [Fact]
    public async Task Container_that_is_another_items_page_is_not_taken_over()
    {
        // About Ricoh's page key given with "Container is this page" while migrating a sub-page.
        using (var idMap = new IdMapStore(_dbPath))
            idMap.Upsert(new IdMapEntry
            {
                SitecoreItemId = Guid.NewGuid(), OptimizelyKey = "aboutPage", ContentType = "Page",
                SourcePath = "/sitecore/content/Ricoh/RA/home/about-ricoh", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });

        var r = await RunAsync(sourceIsContainer: true);

        var root = Assert.Single(_cms.Created, c => c.DisplayName == "Image Galleries");
        Assert.Equal("aboutPage", root.Container);
        using var check = new IdMapStore(_dbPath);
        Assert.NotEqual("aboutPage", check.GetOptimizelyKey(_root.Id));
    }

    [Fact]
    public async Task Container_with_another_name_is_not_taken_over()
    {
        // About Ricoh's page given for Environment and sustainability, and not in the ID map.
        _cms.Items["aboutPage"] = new Migrator.Core.Abstractions.OptimizelyChildItem { Key = "aboutPage", DisplayName = "About Ricoh", RouteSegment = "about-ricoh" };

        await RunAsync(sourceIsContainer: true);

        Assert.Equal("aboutPage", Assert.Single(_cms.Created, c => c.DisplayName == "Image Galleries").Container);
        using var idMap = new IdMapStore(_dbPath);
        Assert.NotEqual("aboutPage", idMap.GetOptimizelyKey(_root.Id));
    }

    [Fact]
    public async Task Container_with_the_same_name_is_used_as_the_page()
    {
        _cms.Items["aboutPage"] = new Migrator.Core.Abstractions.OptimizelyChildItem { Key = "aboutPage", DisplayName = "Image galleries" };

        await RunAsync(sourceIsContainer: true);

        Assert.DoesNotContain(_cms.Created, c => c.DisplayName == "Image Galleries");
        using var idMap = new IdMapStore(_dbPath);
        Assert.Equal("aboutPage", idMap.GetOptimizelyKey(_root.Id));
    }

    [Fact]
    public async Task Earlier_duplicate_mapping_is_replaced_by_the_container()
    {
        using (var idMap = new IdMapStore(_dbPath))
            idMap.Upsert(new IdMapEntry
            {
                SitecoreItemId = _root.Id, OptimizelyKey = "duplicate", ContentType = "SysContentFolder",
                SourcePath = Root, TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });

        await RunAsync(sourceIsContainer: true);

        Assert.Equal("aboutPage", Assert.Single(_cms.Created, c => c.DisplayName == "Services").Container);
    }

    [Fact]
    public async Task Unchecked_creates_the_path_item_inside_the_container_as_before()
    {
        await RunAsync(sourceIsContainer: false);

        var root = Assert.Single(_cms.Created, c => c.DisplayName == "Image Galleries");
        Assert.Equal("aboutPage", root.Container);
        Assert.Equal($"cms{_cms.Created.IndexOf(root) + 1}", Assert.Single(_cms.Created, c => c.DisplayName == "Services").Container);
    }

    [Fact]
    public async Task Dry_run_does_not_change_the_id_map()
    {
        await RunAsync(sourceIsContainer: true, dryRun: true);

        using var idMap = new IdMapStore(_dbPath);
        Assert.Null(idMap.GetOptimizelyKey(_root.Id));
    }
}
