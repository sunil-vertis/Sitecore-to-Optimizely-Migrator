using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// selectedComponents: List Icon Mirror's "List Icon Left" / "List Icon Right" Multilists pick some of its
/// Icon Mirror children. Each list becomes array[component&lt;IconMirrorItem&gt;] in Multilist order, and
/// the Icon Mirror children are not created as items of their own.
/// </summary>
public sealed class SelectedComponentsTests : IDisposable
{
    private static readonly Guid ListIconMirror = Guid.Parse("96F88820-D0F2-4457-A1B3-B3C3F5633CDF");
    private static readonly Guid IconMirror = Guid.Parse("B43A60F3-0E3B-4FEE-A5D1-BB55AA63CF61");
    private const string Root = "/sitecore/content/Ricoh/RA/home/workspace/Data/List Icon Mirror";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private static MappingConfig Shipped() =>
        MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json")));

    [Fact]
    public async Task Multilist_selections_become_typed_component_lists()
    {
        var a = _sitecore.AddItem(Root + "/Reduce costs", "Icon Mirror", IconMirror, new() { ["Display Text"] = "Reduce costs" });
        var b = _sitecore.AddItem(Root + "/Offer insights", "Icon Mirror", IconMirror, new() { ["Display Text"] = "Offer insights" });
        var c = _sitecore.AddItem(Root + "/Deliver", "Icon Mirror", IconMirror, new() { ["Display Text"] = "Deliver" });
        _sitecore.AddItem(Root, "List Icon Mirror", ListIconMirror, new()
        {
            ["Title"] = "Making your workplace ready",
            ["List Icon Left"] = $"{c.Id:B}|{a.Id:B}",
            ["List Icon Right"] = $"{b.Id:B}"
        });

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "container" },
            Mapping = Shipped(),
            IdMapDatabasePath = _dbPath,
            DryRun = false
        });

        Assert.Equal(MigrationItemStatus.Created, r.Items.Single(i => i.SitecorePath == Root).Status);
        var created = Assert.Single(_cms.Created);
        Assert.Equal("IconMirrorList", created.ContentType);
        var left = Texts(created.Properties["listIconLeft"]);
        Assert.Equal(2, left.Count);
        Assert.Contains("Deliver", left[0]);
        Assert.Contains("Reduce costs", left[1]);
        Assert.Contains("Offer insights", Assert.Single(Texts(created.Properties["listIconRight"])));
    }

    // Each entry is { "properties": { "displayText": { "value": <rich text> } } }.
    private static List<string> Texts(object? list) =>
        Assert.IsAssignableFrom<IEnumerable<object>>(list)
            .Select(e => (IReadOnlyDictionary<string, object?>)e)
            .Select(e => (IReadOnlyDictionary<string, object?>)e["properties"]!)
            .Select(p => System.Text.Json.JsonSerializer.Serialize(p["displayText"]))
            .ToList();
}
