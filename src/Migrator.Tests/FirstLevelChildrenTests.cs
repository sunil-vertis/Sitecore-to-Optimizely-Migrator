using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// "First level children": only the direct children of the Sitecore path item are migrated,
/// not the item itself and not deeper descendants.
/// </summary>
public sealed class FirstLevelChildrenTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();

    public FirstLevelChildrenTests()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Services", "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Featured", "Gallery Image", ImageTemplate, new() { ["Title"] = "Featured" });
        _sitecore.AddItem(Root + "/Services/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(string path, bool firstLevel) =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = path, FirstLevelChildrenOnly = firstLevel, OptimizelyTargetContainerKey = "container" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false
        });

    [Fact]
    public async Task Only_the_direct_children_are_migrated()
    {
        var r = await RunAsync(Root, firstLevel: true);

        Assert.Equal([Root + "/Featured", Root + "/Services"], r.Items.Select(i => i.SitecorePath).Order());
        Assert.Equal(["Featured", "Services"], _cms.Created.Select(c => c.DisplayName).Order());
        Assert.All(_cms.Created, c => Assert.Equal("container", c.Container));
    }

    [Fact]
    public async Task Unchecked_still_migrates_the_whole_subtree()
    {
        var r = await RunAsync(Root, firstLevel: false);

        Assert.Equal(4, r.Items.Count);
    }

    [Fact]
    public async Task Item_without_children_reports_it()
    {
        var r = await RunAsync(Root + "/Featured", firstLevel: true);

        Assert.Empty(r.Items);
        Assert.Contains(r.ValidationErrors, e => e.Contains("No child items found"));
    }
}
