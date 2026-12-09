using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Sitecore Redirect items become RedirectPage pages, and migrated pages and blocks are published
/// after the last save (folders are not). "Publish migrated" publishes items from the id map.
/// </summary>
public sealed class PublishAndRedirectTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid RedirectTemplate = Guid.Parse("C14B6289-8AC2-439C-9E5B-40DE9F820C3F");
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly PublishingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private MigrationOptions Options(string path, bool publish, bool overwrite = true) => new()
    {
        Sitecore = new SitecoreConnectionSettings(),
        Optimizely = new OptimizelyConnectionSettings(),
        Paths = new PathSettings { SitecoreSourcePath = path, OptimizelyTargetContainerKey = "c" },
        Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
        IdMapDatabasePath = _dbPath,
        DryRun = false,
        OverwriteExisting = overwrite,
        PublishAfterSave = publish
    };

    private void AddGallery()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Services", "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Services/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });
    }

    [Fact]
    public async Task Redirect_item_becomes_a_RedirectPage_with_its_link()
    {
        var path = "/sitecore/content/Ricoh/RA/home/old-page";
        _sitecore.AddItem(path, "Redirect", RedirectTemplate, new()
        {
            ["RedirectUrl"] = """<link linktype="external" url="https://www.ricoh-ap.com/new-page" text="New page" target="" />"""
        });

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(path, publish: false));

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var page = Assert.Single(_cms.Created);
        Assert.Equal("RedirectPage", page.ContentType);
        var link = Assert.IsAssignableFrom<IDictionary<string, object?>>(page.Properties["redirectUrl"]);
        Assert.Equal("https://www.ricoh-ap.com/new-page", link["url"]);
    }

    [Fact]
    public async Task Created_blocks_are_published_once_and_folders_are_not()
    {
        AddGallery();

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root, publish: true));

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var image = Assert.Single(_cms.Created, c => c.ContentType == "GalleryImageItem");
        var key = $"cms{_cms.Created.IndexOf(image) + 1}";
        Assert.Equal([key], _cms.Published);
    }

    [Fact]
    public async Task Nothing_is_published_when_the_option_is_off()
    {
        AddGallery();

        await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root, publish: false));

        Assert.Empty(_cms.Published);
    }

    [Fact]
    public async Task Publish_failure_is_reported_but_the_item_stays_created()
    {
        AddGallery();
        _cms.FailPublish = true;

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root, publish: true));

        Assert.Contains(r.Items, i => i.Status == MigrationItemStatus.Created && i.TemplateName == "Gallery Image");
        Assert.Contains(r.Items, i => i.Status == MigrationItemStatus.Failed && i.Message!.StartsWith("Publish failed"));
    }

    [Fact]
    public async Task Publish_migrated_publishes_id_map_items_under_the_path_except_folders()
    {
        using (var idMap = new IdMapStore(_dbPath))
        {
            void Add(string key, string type, string path) => idMap.Upsert(new IdMapEntry
            {
                SitecoreItemId = Guid.NewGuid(), OptimizelyKey = key, ContentType = type,
                SourcePath = path, TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });
            Add("page", "Page", "/sitecore/content/Ricoh/RA/home/about-ricoh");
            Add("child", "Page", "/sitecore/content/Ricoh/RA/home/about-ricoh/careers");
            Add("folder", "SysContentFolder", "/sitecore/content/Ricoh/RA/home/about-ricoh/Data");
            Add("other", "Page", "/sitecore/content/Ricoh/RA/home/about-ricoh-2");
        }

        var r = await new MigrationEngine(_sitecore, _cms).PublishMigratedAsync(Options("/sitecore/content/Ricoh/RA/home/about-ricoh", publish: true));

        Assert.True(r.Success);
        Assert.Equal(["page", "child"], _cms.Published);
    }

    private sealed class PublishingCms : IOptimizelyClient
    {
        public List<OptimizelyCreateContentRequest> Created { get; } = [];
        public List<string> Published { get; } = [];
        public bool FailPublish { get; set; }

        public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> PublishAsync(string contentKey, string locale, CancellationToken cancellationToken = default)
        {
            if (FailPublish)
                throw new InvalidOperationException("Publish failed (400): required property missing");
            Published.Add(contentKey);
            return Task.FromResult(true);
        }

        public Task<OptimizelyContentResult> CreateContentAsync(OptimizelyCreateContentRequest request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            return Task.FromResult(new OptimizelyContentResult { Key = $"cms{Created.Count}", ContentType = request.ContentType });
        }

        public Task<OptimizelyContentResult> UpdateContentAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OptimizelyContentResult { Key = contentKey });

        public Task<OptimizelyMediaUploadResult> UploadMediaAsync(string fileName, string contentType, byte[] data, string containerKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no media");
    }
}
