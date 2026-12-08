using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

public sealed class PageDataScannerTests
{
    private const string Root = "/sitecore/content/Ricoh/RA/Home/about-ricoh";
    private static readonly Guid PageTemplate = Guid.NewGuid();
    private static readonly Guid DataTemplate = Guid.NewGuid();
    private static readonly Guid CarouselTemplate = Guid.NewGuid();
    private static readonly Guid SlideTemplate = Guid.NewGuid();
    private static readonly Guid VideoTemplate = Guid.NewGuid();

    private readonly FakeSitecore _sitecore = new();

    public PageDataScannerTests()
    {
        _sitecore.AddItem(Root, "Page", PageTemplate, new());
        _sitecore.AddItem(Root + "/Data", "Page Data", DataTemplate, new());
        _sitecore.AddItem(Root + "/Data/Hero", "Carousel", CarouselTemplate, new());
        _sitecore.AddItem(Root + "/Data/Hero/Slide 1", "Carousel Slide", SlideTemplate, new());
        _sitecore.AddItem(Root + "/Data/Hero/Slide 2", "Carousel Slide", SlideTemplate, new());
        _sitecore.AddItem(Root + "/history", "Page", PageTemplate, new());
        _sitecore.AddItem(Root + "/history/Page Data", "Folder", Guid.NewGuid(), new());
        _sitecore.AddItem(Root + "/history/Page Data/Intro video", "Video", VideoTemplate, new());
    }

    private static MappingConfig Mapping() => new()
    {
        Types = [new TypeMapping { SitecoreTemplateId = CarouselTemplate.ToString("B"), OptimizelyContentType = "Carousel" }]
    };

    [Fact]
    public async Task Lists_every_component_in_each_data_folder_with_its_template()
    {
        var r = await new PageDataScanner(_sitecore).ScanAsync(Root, "Page Data", Mapping(), includeSubPages: true);

        Assert.Equal(2, r.FolderCount); // matched by template name ("Data") and by item name ("Page Data")
        Assert.Equal(4, r.Components.Count);
        Assert.DoesNotContain(r.Components, c => c.TemplateName is "Page" or "Page Data" or "Folder");

        var video = Assert.Single(r.Components, c => c.Component == "Intro video");
        Assert.Equal(Root + "/history", video.Page);
        Assert.Equal(VideoTemplate, video.TemplateId);
        Assert.Equal(PageDataScanner.NotMapped, video.OptimizelyType);
        Assert.Equal("Carousel", Assert.Single(r.Components, c => c.Component == "Hero").OptimizelyType);
    }

    [Fact]
    public async Task Summary_counts_each_template_once()
    {
        var r = await new PageDataScanner(_sitecore).ScanAsync(Root, "Page Data", Mapping(), includeSubPages: true);

        var first = r.Summary[0];
        Assert.Equal("Carousel Slide", first.TemplateName);
        Assert.Equal(2, first.Count);
        Assert.Equal(3, r.Summary.Count);
    }

    [Fact]
    public async Task Missing_root_throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PageDataScanner(_sitecore).ScanAsync(Root + "/nope"));
    }
}

public sealed class PageDataScannerScopeTests
{
    private const string Home = "/sitecore/content/Ricoh/RA/Home";
    private readonly FakeSitecore _sitecore = new();

    public PageDataScannerScopeTests()
    {
        _sitecore.AddItem(Home, "Home", Guid.NewGuid(), new());
        _sitecore.AddItem(Home + "/Data", "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem(Home + "/Data/Home banner", "Carousel", Guid.NewGuid(), new());
        _sitecore.AddItem(Home + "/about-ricoh", "Page", Guid.NewGuid(), new());
        _sitecore.AddItem(Home + "/about-ricoh/Data", "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem(Home + "/about-ricoh/Data/Intro", "Text", Guid.NewGuid(), new());
    }

    [Fact]
    public async Task By_default_only_the_pages_own_data_folder_is_listed()
    {
        var r = await new PageDataScanner(_sitecore).ScanAsync(Home);

        Assert.Equal(1, r.FolderCount);
        Assert.Equal(["Home banner"], r.Components.Select(c => c.Component));
    }

    [Fact]
    public async Task A_data_folder_path_lists_only_that_folder()
    {
        var r = await new PageDataScanner(_sitecore).ScanAsync(Home + "/about-ricoh/Data");
        Assert.Equal(["Intro"], r.Components.Select(c => c.Component));

        var f = await new PageDataScanner(_sitecore).ScanFolderAsync(Home + "/about-ricoh/Data");
        Assert.Equal(["Intro"], f.Components.Select(c => c.Component));
        Assert.Equal(Home + "/about-ricoh", f.Components[0].Page);
    }
}
