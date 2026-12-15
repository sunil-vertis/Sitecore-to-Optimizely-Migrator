using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// 'Data blocks into page folders' + 'Also migrate the pages': the bucket pages and article pages are made under
/// their Sitecore parent page, while the data blocks still go into the Shared Blocks folder chain.
/// </summary>
public sealed class PageFoldersWithPagesTests : IDisposable
{
    private const string Root = "/sitecore/content/site/home/insights";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new() { ListCreatedChildren = true };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(bool alsoPages, bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "shared", DataBlocksInPageFolders = true, AlsoMigratePages = alsoPages },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            OverwriteExisting = true,
            DryRun = dryRun
        });

    private void Arrange(bool rootInCms)
    {
        var root = _sitecore.AddItem(Root, "Listing Page", Guid.NewGuid(), new() { ["Title"] = "Insights" });
        _sitecore.AddItem($"{Root}/2023", "Bucket", Guid.NewGuid(), new());
        _sitecore.AddItem($"{Root}/2023/cloud", "Customer Story Page", Guid.NewGuid(), new() { ["Title"] = "Cloud" });
        _sitecore.AddItem($"{Root}/2023/cloud/Data", "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem($"{Root}/2023/cloud/Data/Intro", "Text", Guid.NewGuid(), new() { ["Text"] = "<p>Hi</p>" });
        if (rootInCms)
            using (var idMap = new IdMapStore(_dbPath))
                idMap.Upsert(new IdMapEntry { SitecoreItemId = root.Id, OptimizelyKey = "insightsPage", ContentType = "ListingPage", SourcePath = Root, UpdatedAt = DateTimeOffset.UtcNow });
    }

    private string KeyOf(OptimizelyCreateContentRequest created) => $"cms{_cms.Created.IndexOf(created) + 1}";

    [Fact]
    public async Task Pages_go_under_their_parent_page_and_blocks_into_the_folders()
    {
        Arrange(rootInCms: true);

        var r = await RunAsync(alsoPages: true);

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var bucket = Assert.Single(_cms.Created, c => c.DisplayName == "2023" && !c.IsFolder);
        Assert.Equal("insightsPage", bucket.Container);
        var page = Assert.Single(_cms.Created, c => c.ContentType == "BlogPage");
        Assert.Equal(KeyOf(bucket), page.Container);

        var folder = Assert.Single(_cms.Created, c => c.IsFolder && c.DisplayName == "cloud");
        var text = Assert.Single(_cms.Created, c => c.ContentType == "Text");
        Assert.Equal(KeyOf(folder), text.Container);
        Assert.DoesNotContain(_cms.Created, c => c.Container == "shared" && !c.IsFolder);
        Assert.Empty(_cms.Updated.Where(u => u.Key == "insightsPage"));
    }

    [Fact]
    public async Task Without_the_parent_page_in_the_cms_pages_are_skipped_but_blocks_still_migrate()
    {
        Arrange(rootInCms: false);

        var r = await RunAsync(alsoPages: true);

        Assert.DoesNotContain(_cms.Created, c => c.ContentType is "BlogPage" or "folderPage");
        Assert.Contains(r.Items, i => i.Message!.Contains("is not in the CMS, so the page has nowhere to go"));
        Assert.Single(_cms.Created, c => c.ContentType == "Text");
    }

    [Fact]
    public async Task Dry_run_plans_nested_pages_below_pages_planned_in_the_same_run()
    {
        Arrange(rootInCms: true);

        var r = await RunAsync(alsoPages: true, dryRun: true);

        Assert.DoesNotContain(r.Items, i => i.Message!.Contains("nowhere to go"));
        Assert.Contains(r.Items, i => i.TemplateName == "Bucket" && i.Status == MigrationItemStatus.DryRun);
        Assert.Contains(r.Items, i => i.TemplateName == "Customer Story Page" && i.Status == MigrationItemStatus.DryRun);
        Assert.Empty(_cms.Created);
    }

    [Fact]
    public async Task Without_the_option_pages_are_not_touched()
    {
        Arrange(rootInCms: true);

        await RunAsync(alsoPages: false);

        Assert.DoesNotContain(_cms.Created, c => c.ContentType is "BlogPage" or "folderPage");
        Assert.Single(_cms.Created, c => c.ContentType == "Text");
    }
}
