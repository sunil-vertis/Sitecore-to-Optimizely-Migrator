using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// "Find by Product Categories" (Link List Folder) holds Link Lists, each with Links. The folder becomes a CMS folder
/// and each Link List a ProductLinkList block; its links go inline into the block's link collection.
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

    public LinkListFolderTests()
    {
        // As in the CMS: ProductLinkList.links is a LinkCollection (an array of links).
        _cms.Schemas["ProductLinkList"] = new OptimizelyTypeSchema
        {
            Key = "ProductLinkList",
            Properties =
            {
                ["title"] = new() { Type = "string" },
                ["links"] = new() { Type = "array", ItemType = "link" }
            }
        };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private MigrationOptions Options(string path, bool overwrite = false) => new()
    {
        Sitecore = new SitecoreConnectionSettings(),
        Optimizely = new OptimizelyConnectionSettings(),
        Paths = new PathSettings { SitecoreSourcePath = path, OptimizelyTargetContainerKey = "downloads" },
        Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
        IdMapDatabasePath = _dbPath,
        DryRun = false,
        OverwriteExisting = overwrite
    };

    private void AddList(string list, params string[] links)
    {
        _sitecore.AddItem($"{Root}/{list}", "Link List", ListTemplate, new() { ["Title"] = list });
        foreach (var link in links)
            _sitecore.AddItem($"{Root}/{list}/{link}", "Link", LinkTemplate,
                new() { ["Link"] = $"""<link linktype="external" url="https://example.com/{link.ToLowerInvariant()}" text="{link}" />""" });
    }

    private static List<object> Links(OptimizelyCreateContentRequest block) =>
        Assert.IsAssignableFrom<System.Collections.IEnumerable>(block.Properties["links"]).Cast<object>().ToList();

    [Fact]
    public async Task Link_list_folder_is_a_folder_with_one_ProductLinkList_block_per_list()
    {
        _sitecore.AddItem(Root, "Link List Folder", FolderTemplate, new());
        AddList("Office Solutions", "Driver", "Manual");
        AddList("Software", "Driver", "Manual");

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root));

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var folder = Assert.Single(_cms.Created, c => c.DisplayName == "Find by Product Categories");
        Assert.Equal("SysContentFolder", folder.ContentType);
        var lists = _cms.Created.Where(c => c.ContentType == "ProductLinkList").ToList();
        Assert.Equal(["Office Solutions", "Software"], lists.Select(l => l.DisplayName));
        Assert.All(lists, l =>
        {
            Assert.Equal("cms1", l.Container);
            Assert.Equal(l.DisplayName, l.Properties["title"]);
            Assert.Equal(2, Links(l).Count);
        });
        // The links are inline: no link blocks and no folder per list.
        Assert.DoesNotContain(_cms.Created, c => c.ContentType == "LinkListLink");
        Assert.Single(_cms.Created, c => c.ContentType == "SysContentFolder");
    }

    [Fact]
    public async Task Links_are_plain_link_values_in_Sitecore_order()
    {
        AddList("Software", "Driver", "Manual");

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root + "/Software"));

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var list = Assert.Single(_cms.Created, c => c.ContentType == "ProductLinkList");
        Assert.Equal("downloads", list.Container);
        var links = Links(list);
        Assert.Equal(2, links.Count);
        // Each entry is the link itself, not a block wrapper with contentType/properties.
        Assert.All(links, l =>
        {
            var d = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(l);
            Assert.False(d.ContainsKey("properties"));
            Assert.False(d.ContainsKey("contentType"));
        });
        var json = System.Text.Json.JsonSerializer.Serialize(links);
        Assert.True(json.IndexOf("example.com/driver", StringComparison.Ordinal) < json.IndexOf("example.com/manual", StringComparison.Ordinal));
        Assert.Contains(r.Items, i => i.TemplateName == "Link List" && i.Message!.Contains("links: 2 link(s)"));
    }

    [Fact]
    public async Task Second_run_updates_the_same_block_without_creating_anything()
    {
        _cms.ListCreatedChildren = true;
        AddList("Software", "Driver");
        await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root + "/Software"));
        var createdFirst = _cms.Created.Count;
        _cms.Updated.Clear();

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root + "/Software", overwrite: true));

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        Assert.Equal(createdFirst, _cms.Created.Count);
        var updated = _cms.Updated.First(u => u.Properties.ContainsKey("links"));
        Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(updated.Properties["links"]).Cast<object>());
    }

    [Fact]
    public async Task Link_without_a_value_is_left_out_and_the_list_is_still_saved()
    {
        AddList("Software", "Driver");
        _sitecore.AddItem($"{Root}/Software/Empty", "Link", LinkTemplate, new() { ["Link"] = "" });

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(Options(Root + "/Software"));

        var item = Assert.Single(r.Items, i => i.TemplateName == "Link List");
        Assert.Equal(MigrationItemStatus.Created, item.Status);
        Assert.Contains("no link value, left out: Empty", item.Message);
        Assert.Single(Links(Assert.Single(_cms.Created, c => c.ContentType == "ProductLinkList")));
    }
}
