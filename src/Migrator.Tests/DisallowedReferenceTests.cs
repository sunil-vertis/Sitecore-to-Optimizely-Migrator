using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// A reference to a CMS item whose type the property does not allow (a News date folder in newsFolderLocation,
/// which only takes ListingPage) is left out with a note; the block and its other references are still saved.
/// </summary>
public sealed class DisallowedReferenceTests : IDisposable
{
    private const string Data = "/sitecore/content/site/home/about/Data";
    private static readonly Guid LatestNewsEventsList = Guid.Parse("582BEE36-1150-4A1E-A9D5-E4391DE32C55");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();
    private readonly Guid _newsPage = Guid.NewGuid();
    private readonly Guid _dateFolder = Guid.NewGuid();
    private readonly Guid _listing = Guid.NewGuid();

    public DisallowedReferenceTests()
    {
        using var idMap = new IdMapStore(_dbPath);
        foreach (var (id, key) in new[] { (_newsPage, "newspage"), (_dateFolder, "datefolder"), (_listing, "listing") })
            idMap.Upsert(new IdMapEntry { SitecoreItemId = id, OptimizelyKey = key, ContentType = "x", SourcePath = "/x/" + key, UpdatedAt = DateTimeOffset.UtcNow });
        _cms.ContentTypes["newspage"] = "BlogPage";
        _cms.ContentTypes["datefolder"] = "folderPage";
        _cms.ContentTypes["listing"] = "ListingPage";
        _cms.Schemas["LatestNewsEventsList"] = new OptimizelyTypeSchema
        {
            Key = "LatestNewsEventsList",
            Properties =
            {
                ["news"] = new OptimizelyPropertySchema { Type = "array", ItemType = "content", AllowedTypes = ["BlogPage"] },
                ["newsFolderLocation"] = new OptimizelyPropertySchema { Type = "array", ItemType = "contentReference", AllowedTypes = ["ListingPage"] }
            }
        };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private async Task<(MigrationRunResult Result, OptimizelyCreateContentRequest Block)> RunAsync(params Guid[] folders)
    {
        _sitecore.AddItem(Data, "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem($"{Data}/Custom Related News Events", "Latest News Events List", LatestNewsEventsList, new()
        {
            ["News"] = $"{{{_newsPage.ToString().ToUpperInvariant()}}}",
            ["NewsFolderLocation"] = string.Join("|", folders.Select(f => $"{{{f.ToString().ToUpperInvariant()}}}"))
        });
        var result = await new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Data, OptimizelyTargetContainerKey = "folder" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false
        });
        return (result, Assert.Single(_cms.Created, c => c.ContentType == "LatestNewsEventsList"));
    }

    [Fact]
    public async Task Date_folder_is_left_out_of_newsFolderLocation_and_the_news_page_is_kept()
    {
        var (result, block) = await RunAsync(_dateFolder);

        Assert.False(block.Properties.ContainsKey("newsFolderLocation"));
        Assert.Contains("newspage", System.Text.Json.JsonSerializer.Serialize(block.Properties["news"]));
        Assert.Contains(result.Items, i => i.Message!.Contains("newsFolderLocation: left out 1 reference(s) to folderPage"));
        Assert.DoesNotContain(result.Items, i => i.Status == MigrationItemStatus.Failed);
    }

    [Fact]
    public async Task Allowed_listing_page_is_kept_next_to_a_left_out_date_folder()
    {
        var (_, block) = await RunAsync(_listing, _dateFolder);

        var folders = System.Text.Json.JsonSerializer.Serialize(block.Properties["newsFolderLocation"]);
        Assert.Contains("listing", folders);
        Assert.DoesNotContain("datefolder", folders);
    }
}
