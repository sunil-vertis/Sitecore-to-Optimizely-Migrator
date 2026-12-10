using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Pass C (patch references) used to save every item a second time, adding a CMS version and doubling the run.
/// It now saves only items whose properties changed after Pass B.
/// </summary>
public sealed class PassCEfficiencyTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    [Fact]
    public async Task Items_with_nothing_to_patch_are_saved_once()
    {
        _sitecore.AddItem(Root, "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/IT Services", "Gallery Image", ImageTemplate, new() { ["Title"] = "IT services" });
        _sitecore.AddItem(Root + "/Print", "Gallery Image", ImageTemplate, new() { ["Title"] = "Print" });

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "c" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            OverwriteExisting = true
        });

        Assert.Equal(2, _cms.Created.Count(c => c.ContentType == "GalleryImageItem"));
        Assert.Empty(_cms.Updated);
        Assert.DoesNotContain(r.Items, i => i.Message?.StartsWith("Patched references") == true);
    }
}
