using Microsoft.Data.Sqlite;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Migrator.Core.Transforms;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// Sitecore "Related Product Items" (RelatedProductsFolder / RelatedProductItem) → CMS folders and
/// RelatedProductItem blocks. Brochure links become Media links to the DAM file; drivers and
/// manuals keep their external URL.
/// </summary>
public sealed class RelatedProductItemsFolderTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Related Product Items/Commercial and Industrial Printing Solutions";
    private const string Container = "90454de3d874477aa4403238975a207a";
    private static readonly Guid FolderTemplate = Guid.Parse("b2d03713-b4bd-4a50-9752-783797177996");
    private static readonly Guid ItemTemplate = Guid.Parse("724e3fda-c0bd-453e-903a-c4afe04939e5");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();
    private readonly SitecoreItemDto _brochure;

    public RelatedProductItemsFolderTests()
    {
        _brochure = _sitecore.AddMedia("/sitecore/media library/ALL REGIONAL/Files/PDF/Products_Brochure/Cut_Sheet/RICOH Pro 8300S Brochure");

        _sitecore.AddItem(Root, "RelatedProductsFolder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Cut Sheet", "RelatedProductsFolder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Cut Sheet/Pro 8300S", "RelatedProductsFolder", FolderTemplate, new());
        _sitecore.AddItem(Root + "/Cut Sheet/Pro 8300S/Product Brochure", "RelatedProductItem", ItemTemplate, new()
        {
            ["Title"] = "Product Brochure",
            ["SearchTitle"] = "Pro 8300S",
            ["Type"] = "Product Brochure",
            ["Link"] = $"""<link linktype="media" target="" id="{_brochure.Id.ToString("B").ToUpperInvariant()}" />"""
        });
        _sitecore.AddItem(Root + "/Cut Sheet/Pro 8300S/Driver", "RelatedProductItem", ItemTemplate, new()
        {
            ["Title"] = "Driver",
            ["SearchTitle"] = "Pro 8300S",
            ["Type"] = "Driver",
            ["Link"] = """<link text="Driver" linktype="external" url="http://support.ricoh.com/bb/html/dr_ut_e/apc/model/e_36ac/e_36ac.htm" anchor="" target="" />"""
        });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private static MappingConfig ShippedMapping()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json");
        return MappingLoader.LoadFromFile(Path.GetFullPath(file));
    }

    private Task<MigrationRunResult> RunAsync(bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = Container },
            Mapping = ShippedMapping(),
            IdMapDatabasePath = _dbPath,
            DryRun = dryRun,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    [Fact]
    public async Task Folders_are_mirrored_and_items_become_RelatedProductItem_blocks_inside_them()
    {
        var r = await RunAsync();

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        var created = _cms.Created;
        var root = Assert.Single(created, c => c.DisplayName == "Commercial and Industrial Printing Solutions");
        Assert.True(root.IsFolder);
        Assert.Equal(Container, root.Container);
        var cutSheet = created.Single(c => c.DisplayName == "Cut Sheet");
        var pro = created.Single(c => c.DisplayName == "Pro 8300S");
        Assert.Equal(KeyOf(root), cutSheet.Container);
        Assert.Equal(KeyOf(cutSheet), pro.Container);

        var blocks = created.Where(c => c.ContentType == "RelatedProductItem").ToList();
        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b => Assert.Equal(KeyOf(pro), b.Container));

        var brochure = blocks.Single(b => b.DisplayName == "Product Brochure");
        Assert.Equal("Product Brochure", brochure.Properties["title"]);
        Assert.Equal("Pro 8300S", brochure.Properties["searchTitle"]);
        Assert.Equal("Product Brochure", brochure.Properties["type"]);
        var pdf = Assert.Single(_dam.AssetsWithGuid(_brochure.Id));
        Assert.Equal($"graph://cmp/cmp_PublicRawFileAsset/{pdf.Id}", brochure.Properties["link"]);

        var driver = blocks.Single(b => b.DisplayName == "Driver");
        Assert.Equal("http://support.ricoh.com/bb/html/dr_ut_e/apc/model/e_36ac/e_36ac.htm", driver.Properties["link"]);
        Assert.Equal("Driver", driver.Properties["type"]);
    }

    private string KeyOf(Migrator.Core.Abstractions.OptimizelyCreateContentRequest request) => $"cms{_cms.Created.IndexOf(request) + 1}";

    [Fact]
    public async Task Rerun_creates_nothing_new_and_uploads_the_brochure_once()
    {
        await RunAsync();
        var count = _cms.Created.Count;

        await RunAsync();

        Assert.Equal(count, _cms.Created.Count);
        Assert.Equal(1, _dam.Uploads);
    }

    [Fact]
    public async Task Dry_run_writes_nothing()
    {
        var r = await RunAsync(dryRun: true);

        Assert.Empty(_cms.Created);
        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(2, r.Items.Count(i => i.TemplateName == "RelatedProductItem" && i.Status == MigrationItemStatus.DryRun));
    }

    private static FieldTransformContext Context(Func<Guid, string?>? keys = null, Func<Guid, Task<string?>>? upload = null) => new()
    {
        Item = new SitecoreItemDto(Guid.NewGuid(), "/x", "x", "x", Guid.NewGuid(), "RelatedProductItem", "en", new Dictionary<string, SitecoreFieldValue>(), []),
        FieldMapping = new FieldMapping { Sitecore = "Link", Optimizely = "link", Kind = "urlLink" },
        ResolveOptimizelyKey = keys ?? (_ => null),
        ResolveOrUploadMediaAsync = upload ?? (_ => Task.FromResult<string?>(null))
    };

    private static Task<object?> Transform(string value, FieldTransformContext ctx) =>
        new UrlLinkTransformer().TransformAsync(new SitecoreFieldValue("Link", "General Link", value, value), ctx);

    [Theory]
    [InlineData("""<link linktype="external" url="https://support.ricoh.com/a.htm" anchor="" target="" />""", "https://support.ricoh.com/a.htm")]
    [InlineData("""<link linktype="external" url="https://x.com/p" querystring="a=1" anchor="top" />""", "https://x.com/p?a=1#top")]
    [InlineData("""<link linktype="mailto" url="mailto:info@example.com" />""", "mailto:info@example.com")]
    [InlineData("""<link linktype="anchor" anchor="specs" />""", "#specs")]
    [InlineData("https://plain.example/url", "https://plain.example/url")]
    [InlineData("", null)]
    [InlineData("""<link linktype="external" url="" />""", null)]
    [InlineData("<broken", null)]
    public async Task Url_links_keep_their_address(string value, string? expected)
    {
        Assert.Equal(expected, await Transform(value, Context()));
    }

    [Fact]
    public async Task Media_link_becomes_the_DAM_reference_and_is_put_in_the_DAM_first()
    {
        var id = Guid.NewGuid();
        var uploaded = new List<Guid>();
        var ctx = Context(upload: m => { uploaded.Add(m); return Task.FromResult<string?>("graph://cmp/cmp_PublicRawFileAsset/abc"); });

        var result = await Transform($"""<link linktype="media" id="{id:B}" />""", ctx);

        Assert.Equal("graph://cmp/cmp_PublicRawFileAsset/abc", result);
        Assert.Equal([id], uploaded);
    }

    [Fact]
    public async Task Internal_link_points_to_the_migrated_item_or_is_left_empty()
    {
        var page = Guid.NewGuid();
        var link = $"""<link linktype="internal" id="{page:B}" url="/products/x" />""";

        Assert.Equal("cms://content/abc123", await Transform(link, Context(keys: g => g == page ? "abc123" : null)));
        Assert.Null(await Transform(link, Context()));
    }
}
