using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// CarouselBanner.slides only holds CarouselBannerSlide components, while Sitecore puts ordinary Carousel Slide items
/// (mapped to CarouselSlide) under the banner. Each slide is fitted to CarouselBannerSlide before saving.
/// </summary>
public sealed class InlineItemTypeTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RTH/home/Data/Vertical Carousel Banner";
    private static readonly Guid BannerTemplate = Guid.Parse("AC6A0726-0754-4ED1-8B02-761621C66EC8");
    private static readonly Guid SlideTemplate = Guid.Parse("739E5856-DC07-475D-B111-E63AA278EED0");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    [Fact]
    public async Task Carousel_slides_in_a_banner_are_fitted_to_CarouselBannerSlide()
    {
        _cms.Schemas["CarouselBanner"] = new OptimizelyTypeSchema
        {
            Key = "CarouselBanner",
            Properties = { ["slides"] = new() { Type = "array", ItemType = "component", ItemContentType = "CarouselBannerSlide" } }
        };
        _cms.Schemas["CarouselBannerSlide"] = new OptimizelyTypeSchema
        {
            Key = "CarouselBannerSlide",
            Properties = { ["slideTitle"] = new() { Type = "string" }, ["slideText"] = new() { Type = "string" } }
        };
        _sitecore.AddItem(Root, "Carousel Banner", BannerTemplate, new());
        _sitecore.AddItem(Root + "/Purchasing Toner", "Carousel Slide", SlideTemplate, new()
        {
            ["SlideTitle"] = "Purchasing Toner",
            ["SlideText"] = "<p>Buy toner</p>",
            ["ButtonText"] = "Shop now",
            ["ButtonText2"] = "More"
        });

        var r = await new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "home" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false
        });

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var banner = Assert.Single(_cms.Created, c => c.ContentType == "CarouselBanner");
        var slide = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(banner.Properties["slides"]).Cast<object>()));
        var props = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(slide["properties"]);
        Assert.DoesNotContain("buttonText", props.Keys);
        Assert.DoesNotContain("buttonText2", props.Keys);
        Assert.False(slide.ContainsKey("contentType"));
        string? Value(string name) => (Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(props[name]))["value"] as string;
        Assert.Equal("Purchasing Toner", Value("slideTitle"));
        Assert.Contains("Buy toner", Value("slideText"));
        Assert.Contains(r.Items, i => i.TemplateName == "Carousel Banner" && i.Message!.Contains("as CarouselBannerSlide"));
    }
}
