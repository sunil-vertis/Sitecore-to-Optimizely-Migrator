using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Comma-separated Sitecore GUIDs leave those items, and every item under them, out of the run.
/// A skipped child is also left out of a parent's inline list.
/// </summary>
public sealed class SkipItemTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private const string Data = "/sitecore/content/Ricoh/RA/home/about-ricoh/Data";
    private static readonly Guid GalleryTemplate = Guid.Parse("fbbc1749-e052-4c1b-91e9-7cd831e1e8af");
    private static readonly Guid FolderTemplate = Guid.Parse("db228007-c74f-4343-8f4b-9b488c8c076f");
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");
    private static readonly Guid CarouselTemplate = Guid.Parse("69a6d92a-bf67-4821-a437-453a6cfba8e1");
    private static readonly Guid SlideTemplate = Guid.Parse("739e5856-dc07-475d-b111-e63aa278eed0");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    [Fact]
    public void Blank_text_skips_nothing_and_braced_guids_are_read()
    {
        Assert.True(MigrationOptions.TryParseSkipItemIds("  ", out var none, out var noneInvalid));
        Assert.Empty(none);
        Assert.Empty(noneInvalid);

        var id = Guid.Parse("39c7dd16-5b9c-424d-a1f3-25f06bdd6844");
        Assert.True(MigrationOptions.TryParseSkipItemIds($"{{{id}}}, {id}", out var ids, out var invalid));
        Assert.Equal([id], ids);
        Assert.Empty(invalid);

        Assert.False(MigrationOptions.TryParseSkipItemIds($"{id}, not-a-guid", out _, out var bad));
        Assert.Equal(["not-a-guid"], bad);
    }

    [Fact]
    public async Task Listed_item_and_its_children_are_skipped()
    {
        _sitecore.AddItem(Root, "Custom Gallery", GalleryTemplate, new());
        _sitecore.AddItem(Root + "/Keep", "Gallery Image", ImageTemplate, new() { ["Title"] = "Keep" });
        var folder = _sitecore.AddItem(Root + "/Skip Me", "Gallery Folder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Skip Me/Nested", "Gallery Image", ImageTemplate, new() { ["Title"] = "Nested" });

        var r = await RunAsync(Root, new HashSet<Guid> { folder.Id });

        Assert.Equal(
            [Root + "/Skip Me", Root + "/Skip Me/Nested"],
            r.Items.Where(i => i.Status == MigrationItemStatus.Skipped).Select(i => i.SitecorePath).Order());
        Assert.Contains(r.Items, i => i.SitecorePath == Root + "/Skip Me" && i.Message!.Contains("in the skip list"));
        Assert.Contains(r.Items, i => i.SitecorePath == Root + "/Skip Me/Nested" && i.Message!.Contains("parent item"));
        Assert.Equal(["Image Galleries", "Keep"], _cms.Created.Select(c => c.DisplayName).Order());
    }

    [Fact]
    public async Task Skipped_child_is_left_out_of_the_parent_list()
    {
        var carousel = Data + "/Carousel";
        _sitecore.AddItem(carousel, "Carousel", CarouselTemplate, new());
        var left = _sitecore.AddItem(carousel + "/Left", "Carousel Slide", SlideTemplate, new() { ["SlideTitle"] = "Left" });
        _sitecore.AddItem(carousel + "/Right", "Carousel Slide", SlideTemplate, new() { ["SlideTitle"] = "Right" });

        var r = await RunAsync(carousel, new HashSet<Guid> { left.Id }, useDam: true);

        var created = Assert.Single(_cms.Created);
        var slides = Assert.IsAssignableFrom<IEnumerable<object>>(created.Properties["carouselSlides"]).ToList();
        var slide = Assert.Single(slides);
        var props = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(slide)["properties"]);
        var title = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(props["slideTitle"]);
        Assert.Equal("Right", title["value"]);
        Assert.Contains(r.Items, i => i.SitecoreId == left.Id && i.Status == MigrationItemStatus.Skipped);
    }

    private Task<MigrationRunResult> RunAsync(string path, IReadOnlySet<Guid> skip, bool useDam = false) =>
        new MigrationEngine(_sitecore, _cms, dam: useDam ? _dam : null).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = path, OptimizelyTargetContainerKey = "container" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            UseDam = useDam,
            Dam = useDam ? new DamConnectionSettings { FolderId = FakeDam.RootFolderId } : null,
            SkipItemIds = skip
        });
}
