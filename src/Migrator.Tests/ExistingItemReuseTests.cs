using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// When an item is not in the id map (for example after the id map was cleared) but an item with the same
/// type and name already exists in the target container, it is reused instead of created a second time.
/// </summary>
public sealed class ExistingItemReuseTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly CmsWithChildren _cms = new();
    private readonly SitecoreItemDto _services;
    private readonly SitecoreItemDto _image;

    public ExistingItemReuseTests()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _services = _sitecore.AddItem(Root + "/Services", "Gallery Folder", FolderTemplate, new());
        _image = _sitecore.AddItem(Root + "/Services/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(bool overwrite = true, bool firstLevel = false, string container = "aboutPage") =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, SourceIsContainer = !firstLevel, FirstLevelChildrenOnly = firstLevel, OptimizelyTargetContainerKey = container },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            OverwriteExisting = overwrite
        });

    [Fact]
    public async Task Existing_folder_and_block_with_the_same_name_are_reused_not_duplicated()
    {
        _cms.Children["aboutPage"] = [new() { Key = "oldServices", ContentType = "SysContentFolder", DisplayName = "Services" }];
        _cms.Children["oldServices"] = [new() { Key = "oldImage", ContentType = "GalleryImageItem", DisplayName = "IT Services" }];

        var r = await RunAsync();

        Assert.Empty(_cms.Created);
        Assert.Contains("oldImage", _cms.Updated);
        using var idMap = new IdMapStore(_dbPath);
        Assert.Equal("oldServices", idMap.GetOptimizelyKey(_services.Id));
        Assert.Equal("oldImage", idMap.GetOptimizelyKey(_image.Id));
        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
    }

    [Fact]
    public async Task Page_is_matched_by_its_url_segment_too()
    {
        _cms.Children["aboutPage"] = [new() { Key = "oldServices", ContentType = "SysContentFolder", DisplayName = "Renamed", RouteSegment = "services" }];

        await RunAsync();

        Assert.DoesNotContain(_cms.Created, c => c.DisplayName == "Services");
    }

    [Fact]
    public async Task Item_with_the_same_name_but_another_type_is_not_reused()
    {
        _cms.Children["aboutPage"] = [new() { Key = "page", ContentType = "Page", DisplayName = "Services" }];

        await RunAsync();

        Assert.Equal("aboutPage", Assert.Single(_cms.Created, c => c.DisplayName == "Services").Container);
    }

    [Fact]
    public async Task Item_already_mapped_to_another_Sitecore_item_is_not_reused()
    {
        _cms.Children["aboutPage"] = [new() { Key = "taken", ContentType = "SysContentFolder", DisplayName = "Services" }];
        using (var idMap = new IdMapStore(_dbPath))
            idMap.Upsert(new IdMapEntry
            {
                SitecoreItemId = Guid.NewGuid(), OptimizelyKey = "taken", ContentType = "SysContentFolder",
                SourcePath = "/other", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });

        await RunAsync();

        Assert.Single(_cms.Created, c => c.DisplayName == "Services");
    }

    [Fact]
    public async Task Items_deleted_in_the_CMS_are_created_again()
    {
        using (var idMap = new IdMapStore(_dbPath))
        {
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _services.Id, OptimizelyKey = "deletedFolder", ContentType = "SysContentFolder", SourcePath = "/s", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _image.Id, OptimizelyKey = "deletedImage", ContentType = "GalleryImageItem", SourcePath = "/i", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
        }
        _cms.Deleted.UnionWith(["deletedFolder", "deletedImage"]);

        var r = await RunAsync();

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var folder = Assert.Single(_cms.Created, c => c.DisplayName == "Services");
        Assert.Equal("aboutPage", folder.Container);
        var image = Assert.Single(_cms.Created, c => c.DisplayName == "IT Services");
        Assert.Equal($"cms{_cms.Created.IndexOf(folder) + 1}", image.Container);
    }

    [Fact]
    public async Task Existing_item_under_another_parent_is_moved_under_its_Sitecore_parent()
    {
        using (var idMap = new IdMapStore(_dbPath))
        {
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _services.Id, OptimizelyKey = "services", ContentType = "SysContentFolder", SourcePath = "/s", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _image.Id, OptimizelyKey = "image", ContentType = "GalleryImageItem", SourcePath = "/i", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
        }
        _cms.Containers["image"] = "home";

        var r = await RunAsync();

        Assert.Contains(("image", "services"), _cms.Moves);
        Assert.Contains("Moved from home to services", Assert.Single(r.Items, i => i.SitecorePath.EndsWith("IT Services") && i.Status == MigrationItemStatus.Updated && i.Message!.StartsWith("Updated")).Message);
        Assert.Empty(_cms.Created);
    }

    [Fact]
    public async Task First_level_run_with_another_container_does_not_take_pages_out_of_their_parent()
    {
        // About Ricoh's sub-pages run with "First level children" and the Home key: they stay in About Ricoh.
        using (var idMap = new IdMapStore(_dbPath))
        {
            idMap.Upsert(new IdMapEntry { SitecoreItemId = Guid.NewGuid(), OptimizelyKey = "galleriesPage", ContentType = "Page", SourcePath = Root, TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _services.Id, OptimizelyKey = "services", ContentType = "SysContentFolder", SourcePath = Root + "/Services", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
        }
        _cms.Containers["services"] = "galleriesPage";

        var r = await RunAsync(overwrite: false, firstLevel: true, container: "home");

        Assert.Empty(_cms.Moves);
        Assert.Contains("Not moved to home", Assert.Single(r.Items, i => i.SitecorePath == Root + "/Services").Message);
    }

    [Fact]
    public async Task Folder_already_mapped_under_another_parent_is_moved_too()
    {
        using (var idMap = new IdMapStore(_dbPath))
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _services.Id, OptimizelyKey = "services", ContentType = "SysContentFolder", SourcePath = "/s", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow });
        _cms.Containers["services"] = "oldAboutPage";

        var r = await RunAsync(overwrite: false);

        Assert.Contains(("services", "aboutPage"), _cms.Moves);
        var folder = Assert.Single(r.Items, i => i.SitecorePath.EndsWith("/Services"));
        Assert.Equal(MigrationItemStatus.Skipped, folder.Status);
        Assert.Contains("Moved from oldAboutPage to aboutPage", folder.Message);
    }

    private sealed class CmsWithChildren : IOptimizelyClient
    {
        public Dictionary<string, List<OptimizelyChildItem>> Children { get; } = new();
        public List<OptimizelyCreateContentRequest> Created { get; } = [];
        public List<string> Updated { get; } = [];
        public HashSet<string> Deleted { get; } = [];
        public Dictionary<string, string> Containers { get; } = new();
        public List<(string Key, string To)> Moves { get; } = [];

        public Task<string?> GetContainerAsync(string contentKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Containers.TryGetValue(contentKey, out var c) ? c : null);

        public Task MoveAsync(string contentKey, string containerKey, CancellationToken cancellationToken = default)
        {
            Moves.Add((contentKey, containerKey));
            Containers[contentKey] = containerKey;
            return Task.CompletedTask;
        }

        public Task<bool> ContentExistsAsync(string contentKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(!Deleted.Contains(contentKey));

        public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<IReadOnlyList<OptimizelyChildItem>> GetChildrenAsync(string containerKey, string locale, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OptimizelyChildItem>>(Children.TryGetValue(containerKey, out var c) ? c : []);

        public Task<OptimizelyContentResult> CreateContentAsync(OptimizelyCreateContentRequest request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            return Task.FromResult(new OptimizelyContentResult { Key = $"cms{Created.Count}", ContentType = request.ContentType });
        }

        public Task<OptimizelyContentResult> UpdateContentAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default)
        {
            if (Deleted.Contains(contentKey))
                throw new InvalidOperationException($"Update content failed (400): The content item with key '{contentKey}' has been deleted and can therefore not be modified.");
            Updated.Add(contentKey);
            return Task.FromResult(new OptimizelyContentResult { Key = contentKey });
        }

        public Task<OptimizelyMediaUploadResult> UploadMediaAsync(string fileName, string contentType, byte[] data, string containerKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no media");
    }
}
