using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Migrator.Core.Transforms;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Product pages migrate as RelatedProductItem blocks into a fixed CMS folder. The block's link is
/// the file the page links to (its brochure), as a DAM reference the CMS shows as Media.
/// </summary>
public sealed class RelatedProductItemTests : IDisposable
{
    private const string Home = "/sitecore/content/Ricoh/MVP/home";
    private const string PagePath = Home + "/Products/Commercial Industrial Printers/Production Cut Sheet/Pro 8400S";
    private const string Folder = "90454de3d874477aa4403238975a207a";
    private static readonly Guid PageTemplate = Guid.Parse("f9d3ec11-3375-4e1e-8bfc-aa6137ac5375");
    private static readonly Guid TextTemplate = Guid.Parse("b8f5894c-b493-4016-bf78-4090b0a2fd16");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();
    private readonly SitecoreItemDto _brochure;
    private readonly SitecoreItemDto _datasheet;

    public RelatedProductItemTests()
    {
        _brochure = _sitecore.AddMedia("/sitecore/media library/ALL REGIONAL/Files/PDF/Cut_Sheet/RICOH Pro 8400S Brochure v10");
        _datasheet = _sitecore.AddMedia("/sitecore/media library/ALL REGIONAL/Files/PDF/Cut_Sheet/Pro 8400S Datasheet");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    /// <summary>The Ricoh shape: layout shows Text 2 first, then Text 1 (which holds the brochure button).</summary>
    private void AddProductPage(string? text1 = null, string text2 = "", string? pageContent = null)
    {
        var layout =
            $$"""
            <r xmlns:p="p" xmlns:s="s" p:p="1"><d id="{{SitecoreLayout.DefaultDeviceId}}">
              <r uid="{00000000-0000-0000-0000-000000000001}" p:before="*" s:ds="local:/Data/Text 2" s:ph="main" />
              <r uid="{00000000-0000-0000-0000-000000000002}" s:ds="local:/Data/Text 1" s:ph="main" />
            </d></r>
            """;
        var fields = new Dictionary<string, string>
        {
            ["Title"] = "Pro 8400S",
            ["BrowserTitle"] = "Pro 8400S | Production Cut Sheet | Ricoh ",
            ["MetaDescription"] = "Streamline your document processes.",
            ["NavigationTitle"] = "$name",
            ["__Final Renderings"] = layout
        };
        if (pageContent is not null)
            fields["Content"] = pageContent;
        _sitecore.AddItem(PagePath, "Mvp Product Page", PageTemplate, fields);
        _sitecore.AddItem(PagePath + "/Data/Text 1", "Text", TextTemplate, new()
        {
            ["Text"] = text1 ?? $"""<p>Intro</p><p><a href="-/media/{_brochure.Id:N}.ashx" class="btn">Download PDF brochure</a></p>"""
        });
        _sitecore.AddItem(PagePath + "/Data/Text 2", "Text", TextTemplate, new() { ["Text"] = text2 });
    }

    private static MappingConfig Mapping(bool skipDescendants = true) => new()
    {
        Types =
        [
            new TypeMapping
            {
                SitecoreTemplateId = PageTemplate.ToString("B"), SitecoreTemplateName = "Product Page",
                OptimizelyContentType = "RelatedProductItem", CreateAs = "component", TargetContainerKey = Folder,
                SkipDescendants = skipDescendants,
                IgnoreFields = ["NavigationTitle", "Content"],
                Fields =
                [
                    new FieldMapping { Sitecore = "Title", Optimizely = "title" },
                    new FieldMapping { Sitecore = "BrowserTitle", Optimizely = "searchTitle" },
                    new FieldMapping { Sitecore = "MetaDescription", Optimizely = "description" },
                    new FieldMapping { Sitecore = "$pageMedia", Optimizely = "link", Kind = "pageMediaLink" }
                ]
            },
            new TypeMapping
            {
                SitecoreTemplateId = TextTemplate.ToString("B"), SitecoreTemplateName = "Text",
                OptimizelyContentType = "Text", CreateAs = "component",
                Fields = [new FieldMapping { Sitecore = "Text", Optimizely = "text", Kind = "richText" }]
            }
        ]
    };

    private Task<MigrationRunResult> RunAsync(bool singleItem = true, bool skipDescendants = true, bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = PagePath, SingleItemOnly = singleItem, OptimizelyTargetContainerKey = "run-container" },
            Mapping = Mapping(skipDescendants),
            IdMapDatabasePath = _dbPath,
            DryRun = dryRun,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    private static string MediaRef(FakeDam.Asset a) => $"graph://cmp/cmp_PublicRawFileAsset/{a.Id}";

    [Fact]
    public async Task Product_page_becomes_a_RelatedProductItem_block_linking_its_brochure_in_the_DAM()
    {
        AddProductPage();

        var r = await RunAsync();

        var block = Assert.Single(_cms.Created);
        Assert.Equal("RelatedProductItem", block.ContentType);
        Assert.Equal(Folder, block.Container);
        Assert.Equal("Pro 8400S", block.DisplayName);
        Assert.Equal("Pro 8400S", block.Properties["title"]);
        Assert.Equal("Pro 8400S | Production Cut Sheet | Ricoh ", block.Properties["searchTitle"]);
        Assert.Equal("Streamline your document processes.", block.Properties["description"]);
        Assert.False(block.Properties.ContainsKey("navigationTitle"));

        var pdf = Assert.Single(_dam.AssetsWithGuid(_brochure.Id));
        Assert.Equal(1, _dam.Uploads);
        Assert.Equal(MediaRef(pdf), block.Properties["link"]);
        Assert.Equal("Sitecore Migration/ALL REGIONAL/Files/PDF/Cut_Sheet", _dam.PathOf(pdf.FolderId));
        Assert.Contains($"link → DAM file {_brochure.Path} (uploaded).", r.Items.Single(i => i.SitecorePath == PagePath).Message);
    }

    [Fact]
    public async Task Brochure_already_in_the_DAM_is_linked_without_uploading_again()
    {
        AddProductPage();
        var folder = _dam.AddFolder("Cut_Sheet", _dam.AddFolder("PDF", _dam.AddFolder("Files", _dam.AddFolder("ALL REGIONAL", FakeDam.RootFolderId).Id).Id).Id);
        var existing = _dam.AddAsset(_brochure.Id, folder.Id, _brochure.Path);

        await RunAsync();

        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(MediaRef(existing), Assert.Single(_cms.Created).Properties["link"]);
    }

    [Fact]
    public async Task First_file_link_in_page_order_wins_and_images_are_not_links()
    {
        // Text 2 is shown first: an image (src) and then a link to the datasheet.
        AddProductPage(text2: $"""<img src="-/media/{_brochure.Id:N}.ashx" /><a href="/-/media/{_datasheet.Id:N}.ashx">Datasheet</a>""");

        await RunAsync();

        var sheet = Assert.Single(_dam.AssetsWithGuid(_datasheet.Id));
        Assert.Equal(MediaRef(sheet), Assert.Single(_cms.Created).Properties["link"]);
        Assert.Empty(_dam.AssetsWithGuid(_brochure.Id));
    }

    [Fact]
    public async Task Page_without_a_file_link_gets_no_link()
    {
        AddProductPage(text1: "<p>No downloads</p>", pageContent: """<a href="/contact">Contact</a>""");

        var r = await RunAsync();

        Assert.False(Assert.Single(_cms.Created).Properties.ContainsKey("link"));
        Assert.Equal(0, _dam.Uploads);
        Assert.Contains("link: no media link found on the page.", r.Items.Single(i => i.SitecorePath == PagePath).Message);
    }

    [Fact]
    public async Task Dry_run_uploads_nothing_and_says_what_would_be_linked()
    {
        AddProductPage();

        var r = await RunAsync(dryRun: true);

        Assert.Empty(_cms.Created);
        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(MigrationItemStatus.DryRun, r.Items.Single(i => i.SitecorePath == PagePath).Status);
    }

    [Fact]
    public async Task Rerun_does_not_create_a_second_block_or_upload_again()
    {
        AddProductPage();

        await RunAsync();
        await RunAsync();

        Assert.Single(_cms.Created);
        Assert.Equal(1, _dam.Uploads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Full_product_run_creates_only_the_block_and_skips_its_components(bool dryRun)
    {
        AddProductPage();

        var r = await RunAsync(singleItem: false, dryRun: dryRun);

        Assert.Equal(dryRun ? 0 : 1, _cms.Created.Count);
        Assert.All(_cms.Created, c => Assert.Equal("RelatedProductItem", c.ContentType));
        var text = r.Items.Single(i => i.SitecorePath == PagePath + "/Data/Text 1");
        Assert.Equal(MigrationItemStatus.Skipped, text.Status);
        Assert.Equal($"Skipped: below {PagePath} (RelatedProductItem), whose child items are not migrated", text.Message);
    }

    [Fact]
    public async Task Without_skipDescendants_items_below_a_block_are_not_created_inside_the_block()
    {
        AddProductPage();

        await RunAsync(singleItem: false, skipDescendants: false);

        Assert.All(_cms.Created.Where(c => c.ContentType == "Text"), t => Assert.Equal("run-container", t.Container));
        Assert.Equal(2, _cms.Created.Count(c => c.ContentType == "Text"));
    }

    [Theory]
    [InlineData(Home + "/Products/Pro 8400S", "/products/pro-8400s")]
    [InlineData(Home + "/About  Us/Our Team", "/about-us/our-team")]
    [InlineData(Home, "/")]
    [InlineData("/sitecore/content/Other/home/x", null)]
    public void Item_urls_come_from_the_path_below_the_site_root(string path, string? url)
    {
        Assert.Equal(url, ItemUrlTransformer.UrlFor(path, Home));
    }

    [Fact]
    public void ItemUrl_without_a_site_root_is_a_mapping_error()
    {
        var config = Mapping();
        config.Types[0].Fields[3] = new FieldMapping { Sitecore = "$url", Optimizely = "link", Kind = "itemUrl" };

        Assert.Contains(MappingValidator.Validate(config).Errors, e => e.Contains("itemUrl but no siteRoot"));
    }

    [Fact]
    public void Shipped_mapping_keeps_product_pages_as_pages_and_maps_Sitecore_RelatedProductItem_to_the_block()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json");
        var config = MappingLoader.LoadFromFile(Path.GetFullPath(file));

        var product = config.Types.Single(t => t.SitecoreTemplateName == "Product Page");
        Assert.Equal("MvpProductPage", product.OptimizelyContentType);
        Assert.Equal("page", product.CreateAs);
        Assert.True(string.IsNullOrEmpty(product.LayoutContentArea));
        Assert.Null(product.TargetContainerKey);
        Assert.False(product.SkipDescendants);

        var related = config.Types.Single(t => t.SitecoreTemplateName == "RelatedProductItem");
        Assert.Equal("RelatedProductItem", related.OptimizelyContentType);
        Assert.Equal("urlLink", related.Fields.Single(f => f.Optimizely == "link").Kind);
        Assert.Empty(MappingValidator.Validate(config).Errors);
    }
}
