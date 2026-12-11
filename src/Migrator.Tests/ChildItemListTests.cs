using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Container blocks (Carousel, Panels, Accordion, Cards, Recommended Resources) keep their items as
/// Sitecore child items. Those children go into the parent's list property and are not created on their own.
/// A list of one component type takes [{ "properties": { … } }]; a list of any content takes inline blocks.
/// </summary>
public sealed class ChildItemListTests : IDisposable
{
    private const string Data = "/sitecore/content/Ricoh/RA/home/about-ricoh/Data";
    private static readonly Guid CarouselTemplate = Guid.Parse("69a6d92a-bf67-4821-a437-453a6cfba8e1");
    private static readonly Guid SlideTemplate = Guid.Parse("739e5856-dc07-475d-b111-e63aa278eed0");
    private static readonly Guid PanelsTemplate = Guid.Parse("46421804-66c4-4bae-9d85-22a789c54dea");
    private static readonly Guid PanelItemTemplate = Guid.Parse("2591ed77-4ece-4a76-a68f-f9fce905192c");
    private static readonly Guid TestimonialTemplate = Guid.Parse("b667b3c0-ce60-4a20-8c31-a88c06827c83");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(string path) =>
        new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = path, OptimizelyTargetContainerKey = "container" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    private static IReadOnlyDictionary<string, object?> Props(object entry) =>
        Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(entry)["properties"]);

    private static object? ValueOf(IReadOnlyDictionary<string, object?> props, string name) =>
        Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(props[name])["value"];

    [Fact]
    public async Task Carousel_slides_go_into_the_carousel_in_order()
    {
        var carousel = Data + "/Carousel Two Column About";
        _sitecore.AddItem(carousel, "Carousel", CarouselTemplate, new());
        _sitecore.AddItem(carousel + "/Carousel Slide left", "Carousel Slide", SlideTemplate, new()
        {
            ["SlideTitle"] = "People and society create the future",
            ["SlideText"] = "<p>Ricoh seeks to achieve business growth.</p>",
            ["ImaginationBubble"] = "1"
        });
        _sitecore.AddItem(carousel + "/Carousel Slide right", "Carousel Slide", SlideTemplate, new() { ["SlideTitle"] = "Right" });

        var r = await RunAsync(carousel);

        var created = Assert.Single(_cms.Created);
        Assert.Equal("Carousel", created.ContentType);
        var slides = Assert.IsAssignableFrom<IEnumerable<object>>(created.Properties["carouselSlides"]).ToList();
        Assert.Equal(2, slides.Count);
        var left = Props(slides[0]);
        Assert.Equal("People and society create the future", ValueOf(left, "slideTitle"));
        Assert.Equal("<p>Ricoh seeks to achieve business growth.</p>",
            Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(ValueOf(left, "slideText"))["html"]);
        Assert.Equal(true, ValueOf(left, "imaginationBubble"));
        Assert.Equal("Right", ValueOf(Props(slides[1]), "slideTitle"));
        // A typed component list entry has only "properties" (the CMS rejects contentType/displayName there).
        Assert.Equal(["properties"], Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(slides[0]).Keys);

        Assert.All(r.Items.Where(i => i.TemplateName == "Carousel Slide"), i =>
        {
            Assert.Equal(MigrationItemStatus.Skipped, i.Status);
            Assert.StartsWith("Placed inside " + carousel, i.Message);
        });
    }

    [Fact]
    public async Task Panel_items_go_into_panels_as_inline_blocks()
    {
        var panels = Data + "/Custom Panels";
        // The CMS list type is not known here (no schema), so the items stay inline.
        _sitecore.AddItem(panels, "Panels", PanelsTemplate, new());
        _sitecore.AddItem(panels + "/Empowering Digital Workplaces", "PanelItem", PanelItemTemplate, new()
        {
            ["Title"] = "Empowering Digital Workplaces",
            ["CtaText"] = "Find out more"
        });

        await RunAsync(panels);

        var created = Assert.Single(_cms.Created);
        var entry = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.Single(Assert.IsAssignableFrom<IEnumerable<object>>(created.Properties["panelItems"])));
        Assert.Equal("PanelItem", entry["contentType"]);
        Assert.Equal("Empowering Digital Workplaces", entry["displayName"]);
        Assert.Equal("Find out more", ValueOf(Props(entry), "ctaText"));
    }

    [Fact]
    public async Task Panel_items_in_a_CMS_content_area_are_shared_blocks_in_a_folder_named_after_the_panels()
    {
        _cms.Schemas["Panels"] = new Migrator.Core.Abstractions.OptimizelyTypeSchema
        {
            Key = "Panels",
            Properties = { ["panelItems"] = new() { Type = "array", ItemType = "content" } }
        };
        var panels = Data + "/Custom Panels";
        _sitecore.AddItem(panels, "Panels", PanelsTemplate, new());
        _sitecore.AddItem(panels + "/Empowering Digital Workplaces", "PanelItem", PanelItemTemplate, new() { ["Title"] = "Empowering Digital Workplaces" });

        await RunAsync(panels);

        var folder = Assert.Single(_cms.Created, c => c.ContentType == "SysContentFolder");
        Assert.Equal("Custom Panels", folder.DisplayName);
        var item = Assert.Single(_cms.Created, c => c.ContentType == "PanelItem");
        Assert.Equal($"cms{_cms.Created.IndexOf(folder) + 1}", item.Container);
        var patched = Assert.Single(_cms.Updated, u => u.Properties.ContainsKey("panelItems"));
        var entry = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            Assert.Single(Assert.IsAssignableFrom<IEnumerable<object>>(patched.Properties["panelItems"])));
        Assert.Equal($"cms://content/cms{_cms.Created.IndexOf(item) + 1}", entry["reference"]);
    }

    [Fact]
    public async Task Custom_video_sends_only_properties_the_CMS_Video_type_has()
    {
        var mp4 = _sitecore.AddMedia("/sitecore/media library/Videos/awards");
        var thumb = _sitecore.AddMedia("/sitecore/media library/Images/Videos/awards-thumb");
        var path = Data + "/Video";
        _sitecore.AddItem(path, "Custom Video", Guid.Parse("1e134b59-67b2-4611-aab1-6d016fca774b"), new()
        {
            ["YoutubeMovie"] = "abc123",
            ["Width"] = "640",
            ["Height"] = "360",
            ["Autoplay"] = "1",
            ["MovieLength"] = "95",
            ["MP4Movie"] = $"""<link linktype="media" id="{mp4.Id.ToString("B").ToUpperInvariant()}" />""",
            ["MovieThumbnail"] = $"""<image mediaid="{thumb.Id.ToString("B").ToUpperInvariant()}" />"""
        });

        await RunAsync(path);

        var p = Assert.Single(_cms.Created).Properties;
        Assert.Equal("Video", Assert.Single(_cms.Created).ContentType);
        Assert.Equal("abc123", p["youtubeMovie"]);
        // The CMS Video type no longer has these properties, so they are not sent.
        foreach (var gone in new[] { "width", "height", "autoplay", "movieLength", "mp4Movie", "movieThumbnail", "flashPlayer" })
            Assert.False(p.ContainsKey(gone), gone);
    }

    [Fact]
    public async Task Media_link_in_a_Link_property_is_the_DAM_file_so_it_shows_as_Media()
    {
        var photo = _sitecore.AddMedia("/sitecore/media library/Images/Testimonials/ceo");
        var path = Data + "/Testimonial";
        _sitecore.AddItem(path, "Testimonial", TestimonialTemplate, new()
        {
            ["Author"] = "Ricoh CEO",
            ["ImageLink"] = $"""<link linktype="media" text="CEO" id="{photo.Id.ToString("B").ToUpperInvariant()}" />"""
        });

        await RunAsync(path);

        var link = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(Assert.Single(_cms.Created).Properties["imageLink"]);
        var asset = Assert.Single(_dam.AssetsWithGuid(photo.Id));
        Assert.Equal($"cms://content/DamRawFileSource/{asset.Id}", link["url"]);
        Assert.Equal("CEO", link["text"]);
        Assert.False(link.ContainsKey("contentKey"));
    }

    [Fact]
    public async Task Split_width_hero_main_image_comes_from_its_Img_child_item()
    {
        var picture = _sitecore.AddMedia("/sitecore/media library/Images/Cybersecurity/hero", mimeType: "image/jpeg");
        var list = Data + "/Split Width Hero - Our Cybersecurity Solutions";
        _sitecore.AddItem(list, "Split Width Hero List", Guid.Parse("79997172-4B57-4141-B0B5-EE5E768728B6"), new());
        _sitecore.AddItem(list + "/01", "Split Width Hero", Guid.Parse("2E77BE5E-CF0B-4644-B4B7-B6BF4CC0E2CE"), new()
        {
            ["Title"] = "Modern Workplace Security",
            ["Display Position"] = "Left"
        });
        _sitecore.AddItem(list + "/01/Img", "Carousel Split Width Hero", Guid.NewGuid(), new()
        {
            ["Image"] = $"""<image mediaid="{picture.Id.ToString("B").ToUpperInvariant()}" />"""
        });

        await RunAsync(list);

        var hero = Assert.IsType<Dictionary<string, object?>>(Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(
            Assert.Single(_cms.Created, c => c.ContentType == "SplitWidthHeroList").Properties["heroItems"]).Cast<object>()));
        var props = Assert.IsAssignableFrom<IDictionary<string, object?>>(hero["properties"]);
        string Value(string name) => Assert.IsType<string>(Assert.IsAssignableFrom<IDictionary<string, object?>>(props[name])["value"]);
        var asset = Assert.Single(_dam.AssetsWithGuid(picture.Id));
        Assert.Contains(asset.Id, Value("imageMain"));
        Assert.Equal("left", Value("displayPosition"));
        Assert.DoesNotContain(_cms.Created, c => c.DisplayName == "Img");
    }
}
