using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// A block that is tracked under its page while the folder it now goes to already holds a block with the same type
/// and name (made by hand or by a run on another machine): the block in the folder is used, no second copy is moved in.
/// </summary>
public sealed class ExistingTwinTests : IDisposable
{
    private const string Data = "/sitecore/content/site/home/where-to-buy/Data";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();
    private SitecoreItemDto _text = null!;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private void Arrange(string trackedIn)
    {
        _sitecore.AddItem(Data, "Page Data", Guid.NewGuid(), new());
        _text = _sitecore.AddItem($"{Data}/Intro", "Text", Guid.NewGuid(), new() { ["Text"] = "<p>Hi</p>" });
        using (var idMap = new IdMapStore(_dbPath))
            idMap.Upsert(new IdMapEntry { SitecoreItemId = _text.Id, OptimizelyKey = "old", ContentType = "Text", SourcePath = _text.Path, UpdatedAt = DateTimeOffset.UtcNow });
        _cms.Containers["old"] = trackedIn;
        _cms.ExistingChildren["folder"] = [new OptimizelyChildItem { Key = "twin", ContentType = "Text", DisplayName = "Intro" }];
        if (trackedIn == "folder")
            _cms.ExistingChildren["folder"].Add(new OptimizelyChildItem { Key = "old", ContentType = "Text", DisplayName = "Intro" });
    }

    private Task<MigrationRunResult> RunAsync() =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Data, OptimizelyTargetContainerKey = "folder" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            OverwriteExisting = true,
            DryRun = false
        });

    [Fact]
    public async Task Block_already_in_the_folder_is_used_instead_of_moving_a_second_copy_there()
    {
        Arrange(trackedIn: "page");

        var r = await RunAsync();

        Assert.Empty(_cms.Moves);
        Assert.Empty(_cms.Created);
        Assert.Contains(_cms.Updated, u => u.Key == "twin");
        Assert.DoesNotContain(_cms.Updated, u => u.Key == "old");
        using var idMap = new IdMapStore(_dbPath);
        Assert.Equal("twin", idMap.Get(_text.Id)!.OptimizelyKey);
        Assert.Contains(r.Items, i => i.SitecoreId == _text.Id && i.Message!.Contains("instead of moving old"));
    }

    [Fact]
    public async Task Two_copies_already_in_the_same_folder_are_reported_and_left_alone()
    {
        Arrange(trackedIn: "folder");

        var r = await RunAsync();

        Assert.Empty(_cms.Moves);
        Assert.Contains(_cms.Updated, u => u.Key == "old");
        Assert.Contains(r.Items, i => i.SitecoreId == _text.Id && i.Message!.Contains("Duplicate"));
    }
}
