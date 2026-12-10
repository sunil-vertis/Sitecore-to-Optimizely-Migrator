using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Children of a failed or skipped item are skipped too, and a container of another type
/// ("Container is this page" pointed at Home for a page) is the parent: the item is created inside it.
/// </summary>
public sealed class SkipChildrenTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");
    private static readonly Guid RedirectTemplate = Guid.Parse("C14B6289-8AC2-439C-9E5B-40DE9F820C3F");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly Cms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(string path, bool sourceIsContainer = false, bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = path, SourceIsContainer = sourceIsContainer, OptimizelyTargetContainerKey = "home" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = dryRun,
            OverwriteExisting = true
        });

    [Fact]
    public async Task Children_of_a_failed_item_are_skipped()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Services", "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Services/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });
        _cms.FailCreate = "Services";

        var r = await RunAsync(Root);

        Assert.Equal(MigrationItemStatus.Failed, Assert.Single(r.Items, i => i.SitecorePath == Root + "/Services").Status);
        var child = Assert.Single(r.Items, i => i.SitecorePath == Root + "/Services/IT Services");
        Assert.Equal(MigrationItemStatus.Skipped, child.Status);
        Assert.Contains("was failed", child.Message);
        Assert.DoesNotContain(_cms.Created, c => c.DisplayName == "IT Services");
    }

    [Fact]
    public async Task Children_of_an_unmapped_item_are_skipped_also_in_a_dry_run()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Old", "Unknown Template", Guid.NewGuid(), new());
        _sitecore.AddItem(Root + "/Old/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });

        var r = await RunAsync(Root, dryRun: true);

        var child = Assert.Single(r.Items, i => i.SitecorePath == Root + "/Old/IT Services");
        Assert.Equal(MigrationItemStatus.Skipped, child.Status);
        Assert.Contains("was skipped", child.Message);
    }

    [Fact]
    public async Task Children_of_an_unmapped_Page_Data_folder_still_migrate_under_the_page()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Data", "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem(Root + "/Data/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });

        var r = await RunAsync(Root);

        Assert.Equal(MigrationItemStatus.Created, Assert.Single(r.Items, i => i.SitecorePath == Root + "/Data/IT Services" && i.Message!.StartsWith("Created")).Status);
        Assert.Contains(_cms.Created, c => c.DisplayName == "IT Services");
    }

    [Fact]
    public async Task Customer_story_in_a_bucket_is_a_page_with_its_components_below_it()
    {
        var stories = "/sitecore/content/Ricoh/RA/home/customer-stories";
        var bucket = Guid.Parse("ADB6CA4F-03EF-4F47-B9AC-9CE2BA53FF97");
        _sitecore.AddItem(stories + "/2016", "Bucket", bucket, new());
        _sitecore.AddItem(stories + "/2016/01", "Bucket", bucket, new());
        _sitecore.AddItem(stories + "/2016/01/westpac", "Customer Story Page", Guid.Parse("52DE6DDE-78D2-4EE9-A699-631F1D8AFDE7"), new()
        {
            ["Title"] = "Westpac",
            ["BrowserTitle"] = "Westpac. A Ricoh Customer Success Story",
            ["Page Views"] = "not a number"
        });
        _sitecore.AddItem(stories + "/2016/01/westpac/Data", "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem(stories + "/2016/01/westpac/Data/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });

        var r = await RunAsync(stories + "/2016");

        Assert.DoesNotContain(r.Items, i => i.SitecorePath.Contains("westpac") && !i.SitecorePath.EndsWith("/Data") && i.Status is MigrationItemStatus.Failed or MigrationItemStatus.Skipped);
        var page = Assert.Single(_cms.Created, c => c.DisplayName == "westpac");
        Assert.Equal("Page", page.ContentType);
        Assert.Equal("Westpac. A Ricoh Customer Success Story", page.Properties["browserTitle"]);
        Assert.Contains(_cms.Created, c => c.DisplayName == "IT Services");
    }

    [Fact]
    public async Task Unmapped_item_at_the_Sitecore_path_still_lets_its_children_migrate()
    {
        _sitecore.AddItem(Root, "Unknown Template", Guid.NewGuid(), new());
        _sitecore.AddItem(Root + "/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });

        await RunAsync(Root);

        Assert.Equal("home", Assert.Single(_cms.Created, c => c.DisplayName == "IT Services").Container);
    }

    [Fact]
    public async Task Item_pointed_at_a_container_of_another_type_is_created_inside_it_with_its_children_below_it()
    {
        var campaigns = "/sitecore/content/Ricoh/RA/home/Campaigns";
        _sitecore.AddItem(campaigns, "Redirect", RedirectTemplate, new()
        {
            ["RedirectUrl"] = """<link linktype="external" url="https://example.com/" />"""
        });
        _sitecore.AddItem(campaigns + "/Gallery", "Gallery Image", ImageTemplate, new() { ["Title"] = "Gallery" });
        _cms.Types["home"] = "Home";

        var r = await RunAsync(campaigns, sourceIsContainer: true);

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        Assert.DoesNotContain("home", _cms.Updated);
        var page = Assert.Single(_cms.Created, c => c.ContentType == "RedirectPage");
        Assert.Equal("home", page.Container);
        Assert.Equal($"cms{_cms.Created.IndexOf(page) + 1}", Assert.Single(_cms.Created, c => c.DisplayName == "Gallery").Container);
    }

    private sealed class Cms : IOptimizelyClient
    {
        public List<OptimizelyCreateContentRequest> Created { get; } = [];
        public List<string> Updated { get; } = [];
        public Dictionary<string, string> Types { get; } = new();
        public string? FailCreate { get; set; }

        public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<string?> GetContentTypeAsync(string contentKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Types.TryGetValue(contentKey, out var t) ? t : null);

        public Task<OptimizelyContentResult> CreateContentAsync(OptimizelyCreateContentRequest request, CancellationToken cancellationToken = default)
        {
            if (request.DisplayName == FailCreate)
                throw new InvalidOperationException("Create content failed (400): broken");
            Created.Add(request);
            return Task.FromResult(new OptimizelyContentResult { Key = $"cms{Created.Count}", ContentType = request.ContentType });
        }

        public Task<OptimizelyContentResult> UpdateContentAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default)
        {
            Updated.Add(contentKey);
            return Task.FromResult(new OptimizelyContentResult { Key = contentKey });
        }

        public Task<OptimizelyMediaUploadResult> UploadMediaAsync(string fileName, string contentType, byte[] data, string containerKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no media");
    }
}
