using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// "Find by Product Categories" (Link List Folder) holds Link Lists, each with Links. The CMS StickyLinkList
/// only takes LinkItem, so the folder became a CMS folder and each Link List its own StickyLinkList block with its links.
/// </summary>
public sealed class LinkListFolderTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/home/downloads/Data/Find by Product Categories";
    private static readonly Guid FolderTemplate = Guid.Parse("2FB317E5-509A-4BE9-B348-BF79168665C9");
    private static readonly Guid ListTemplate = Guid.Parse("F7561FFC-C0D8-477F-B53D-2703A4060BE1");
    private static readonly Guid LinkTemplate = Guid.Parse("E24E0789-A058-48BF-ABB6-C69C0E60B6B7");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    [Fact]
    public async Task Link_list_folder_is_a_folder_with_one_StickyLinkList_block_per_list()
    {
        _sitecore.AddItem(Root, "Link List Folder", FolderTemplate, new());
        foreach (var list in new[] { "Office Solutions", "Software" })
        {
            _sitecore.AddItem($"{Root}/{list}", "Link List", ListTemplate, new() { ["Title"] = list });
            _sitecore.AddItem($"{Root}/{list}/Driver", "Link", LinkTemplate, new() { ["Link"] = """<link linktype="external" url="https://example.com/driver" text="Driver" />""" });
            _sitecore.AddItem($"{Root}/{list}/Manual", "Link", LinkTemplate, new() { ["Link"] = """<link linktype="external" url="https://example.com/manual" text="Manual" />""" });
        }

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "downloads" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false
        });

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var folder = Assert.Single(_cms.Created, c => c.DisplayName == "Find by Product Categories");
        Assert.Equal("SysContentFolder", folder.ContentType);
        var lists = _cms.Created.Where(c => c.ContentType == "StickyLinkList").ToList();
        Assert.Equal(["Office Solutions", "Software"], lists.Select(l => l.DisplayName));
        Assert.All(lists, l =>
        {
            Assert.Equal("cms1", l.Container);
            Assert.Equal(2, Assert.IsAssignableFrom<System.Collections.IEnumerable>(l.Properties["links"]).Cast<object>().Count());
            Assert.Equal(l.DisplayName, l.Properties["Title"]);
        });
        Assert.DoesNotContain(_cms.Created, c => c.ContentType == "LinkListLink");
    }

    [Fact]
    public async Task Child_block_type_the_CMS_does_not_allow_is_reported_before_saving()
    {
        _cms.Schemas["StickyLinkList"] = new Migrator.Core.Abstractions.OptimizelyTypeSchema
        {
            Key = "StickyLinkList",
            Properties =
            {
                ["title"] = new() { Type = "string" },
                ["links"] = new() { Type = "array", AllowedTypes = ["LinkItem"] }
            }
        };
        _cms.Schemas["LinkListLink"] = new Migrator.Core.Abstractions.OptimizelyTypeSchema { Key = "LinkListLink", Exists = false };
        _sitecore.AddItem(Root, "Link List Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Software", "Link List", ListTemplate, new() { ["Title"] = "Software" });
        _sitecore.AddItem(Root + "/Software/Driver", "Link", LinkTemplate, new() { ["Link"] = "" });

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "downloads" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath
        });

        Assert.Contains(r.Warnings, w => w.Contains("StickyLinkList.links only allows LinkItem") && w.Contains("LinkListLink"));
        Assert.Contains(r.Warnings, w => w.Contains("LinkListLink, which does not exist"));
    }
}
