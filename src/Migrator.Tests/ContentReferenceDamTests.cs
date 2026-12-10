using Microsoft.Data.Sqlite;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// The CMS REST API rejects a DAM reference (graph://cmp/…) in a Content Reference property
/// ("Could not read value as 'contentReference'"), which failed every product with an image.
/// The image still goes to the DAM; the field is left out so the item is created.
/// </summary>
public sealed class ContentReferenceDamTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Commerce Items/Cut Sheet";
    private static readonly Guid ProductTemplate = Guid.Parse("6424a9a6-cdd5-4fff-ab0c-f614456398df");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private static string KindOf(string field, string kind, Dictionary<string, string>? overrides) =>
        overrides is not null && overrides.TryGetValue(field, out var k) ? k : kind;

    private Task<MigrationRunResult> RunAsync(string path, Dictionary<string, string>? kinds = null, bool overwrite = false) =>
        new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = path, SingleItemOnly = true, OptimizelyTargetContainerKey = "container" },
            Mapping = new MappingConfig
            {
                Types =
                [
                    new TypeMapping
                    {
                        SitecoreTemplateId = ProductTemplate.ToString("B"), SitecoreTemplateName = "mvp_SitecoreProduct",
                        OptimizelyContentType = "SitecoreProduct", CreateAs = "component",
                        Fields =
                        [
                            new FieldMapping { Sitecore = "ModelDisplayName", Optimizely = "modelDisplayName" },
                            new FieldMapping { Sitecore = "MainImage", Optimizely = "mainImage", Kind = KindOf("MainImage", "media", kinds) },
                            new FieldMapping { Sitecore = "Images", Optimizely = "images", Kind = KindOf("Images", "mediaList", kinds) },
                            new FieldMapping { Sitecore = "Related", Optimizely = "relatedProducts", Kind = "contentReferenceList" }
                        ]
                    }
                ]
            },
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            UseDam = true,
            OverwriteExisting = overwrite,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    [Fact]
    public async Task Product_with_DAM_images_is_created_without_the_image_fields_and_says_so()
    {
        var image = _sitecore.AddMedia("/sitecore/media library/Images/Products/409661");
        var other = _sitecore.AddMedia("/sitecore/media library/Images/Products/409661-side");
        var path = Root + "/409661";
        _sitecore.AddItem(path, "mvp_SitecoreProduct", ProductTemplate, new()
        {
            ["ModelDisplayName"] = "Pro 8400S",
            ["MainImage"] = $"""<link linktype="media" target="" id="{image.Id.ToString("B").ToUpperInvariant()}" />""",
            ["Images"] = $"{image.Id:B}|{other.Id:B}"
        });

        var r = await RunAsync(path);

        var item = r.Items.Single(i => i.SitecorePath == path);
        Assert.Equal(MigrationItemStatus.Created, item.Status);
        var created = Assert.Single(_cms.Created);
        Assert.Equal("Pro 8400S", created.Properties["modelDisplayName"]);
        Assert.False(created.Properties.ContainsKey("mainImage"));
        Assert.False(created.Properties.ContainsKey("images"));
        Assert.Contains("mainImage: 1 DAM file(s) not set", item.Message);
        Assert.Contains("images: 2 DAM file(s) not set", item.Message);

        // The images are still in the DAM, once each.
        Assert.Single(_dam.AssetsWithGuid(image.Id));
        Assert.Single(_dam.AssetsWithGuid(other.Id));
        Assert.Equal(2, _dam.Uploads);
    }

    [Fact]
    public async Task Image_content_references_link_the_DAM_image()
    {
        var image = _sitecore.AddMedia("/sitecore/media library/Images/Banners/hero.jpg", mimeType: "image/jpeg");
        var other = _sitecore.AddMedia("/sitecore/media library/Images/Banners/hero-mobile.jpg", mimeType: "image/jpeg");
        var path = Root + "/home-banner";
        _sitecore.AddItem(path, "mvp_SitecoreProduct", ProductTemplate, new()
        {
            ["ModelDisplayName"] = "Hero",
            ["MainImage"] = $"""<link linktype="media" id="{image.Id:B}" />""",
            ["Images"] = $"{other.Id:B}"
        });

        var r = await RunAsync(path);

        var created = Assert.Single(_cms.Created);
        var main = Assert.Single(_dam.AssetsWithGuid(image.Id));
        var mobile = Assert.Single(_dam.AssetsWithGuid(other.Id));
        Assert.Equal("image", main.Type);
        Assert.Equal($"cms://content/DamImageSource/{main.Id}", created.Properties["mainImage"]);
        Assert.Equal(
            [$"cms://content/DamImageSource/{mobile.Id}"],
            Assert.IsAssignableFrom<IEnumerable<string>>(created.Properties["images"]));
        var item = r.Items.Single(i => i.SitecorePath == path);
        Assert.Equal(MigrationItemStatus.Created, item.Status);
        Assert.DoesNotContain("not set", item.Message ?? "");
    }

    [Fact]
    public async Task Image_deleted_in_the_DAM_since_the_last_run_is_uploaded_again()
    {
        var image = _sitecore.AddMedia("/sitecore/media library/Images/Banners/office9.jpg", mimeType: "image/jpeg");
        var path = Root + "/secondary-header";
        _sitecore.AddItem(path, "mvp_SitecoreProduct", ProductTemplate, new()
        {
            ["ModelDisplayName"] = "Header",
            ["MainImage"] = $"""<image mediaid="{image.Id:B}" />"""
        });

        await RunAsync(path);
        var first = Assert.Single(_dam.AssetsWithGuid(image.Id));
        _dam.Assets.Remove(first.Id); // deleted in the DAM

        var r = await RunAsync(path, overwrite: true);

        var again = Assert.Single(_dam.AssetsWithGuid(image.Id));
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal($"cms://content/DamImageSource/{again.Id}", _cms.Updated.Last().Properties["mainImage"]);
    }

    [Fact]
    public async Task Images_mapped_to_URL_properties_get_the_DAM_file()
    {
        var image = _sitecore.AddMedia("/sitecore/media library/Images/Products/409663");
        var other = _sitecore.AddMedia("/sitecore/media library/Images/Products/409663-side");
        var path = Root + "/409663";
        _sitecore.AddItem(path, "mvp_SitecoreProduct", ProductTemplate, new()
        {
            ["ModelDisplayName"] = "Pro 8420",
            ["MainImage"] = $"""<image mediaid="{image.Id.ToString("B").ToUpperInvariant()}" />""",
            ["Images"] = $"{image.Id:B}|{other.Id:B}"
        });
        var urlKinds = new Dictionary<string, string> { ["MainImage"] = "mediaUrl", ["Images"] = "mediaUrlList" };

        var r = await RunAsync(path, urlKinds);

        var item = r.Items.Single(i => i.SitecorePath == path);
        Assert.Equal(MigrationItemStatus.Created, item.Status);
        Assert.DoesNotContain("not set", item.Message);
        var created = Assert.Single(_cms.Created);
        var main = Assert.Single(_dam.AssetsWithGuid(image.Id));
        var side = Assert.Single(_dam.AssetsWithGuid(other.Id));
        Assert.Equal($"graph://cmp/cmp_PublicRawFileAsset/{main.Id}", created.Properties["mainImage"]);
        Assert.Equal(
            [$"graph://cmp/cmp_PublicRawFileAsset/{main.Id}", $"graph://cmp/cmp_PublicRawFileAsset/{side.Id}"],
            Assert.IsAssignableFrom<IEnumerable<string>>(created.Properties["images"]));
        Assert.Equal(2, _dam.Uploads);
    }

    [Fact]
    public void Shipped_mapping_sends_product_images_to_URL_properties()
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"));
        var products = Migrator.Core.Mapping.MappingLoader.LoadFromFile(file).Types.Where(t => t.OptimizelyContentType == "SitecoreProduct").ToList();
        Assert.Equal(["mvp_SitecoreProduct", "SitecoreProduct"], products.Select(p => p.SitecoreTemplateName).Order());
        foreach (var product in products)
        {
            string KindOf(string prop) => product.Fields.Single(f => f.Optimizely == prop).Kind;

            Assert.Equal("mediaUrl", KindOf("mainImage"));
            Assert.Equal("mediaUrl", KindOf("thumbnailImage"));
            Assert.Equal("mediaUrl", KindOf("configuratorImage"));
            Assert.Equal("mediaUrlList", KindOf("images"));
        }
    }

    [Fact]
    public async Task References_to_migrated_CMS_items_are_kept()
    {
        var related = Guid.NewGuid();
        var path = Root + "/409662";
        _sitecore.AddItem(path, "mvp_SitecoreProduct", ProductTemplate, new() { ["ModelDisplayName"] = "Pro 8410", ["Related"] = $"{related:B}" });

        // Pretend the related product was migrated earlier.
        using (var store = new Migrator.Core.IdMap.IdMapStore(_dbPath))
            store.Upsert(new Migrator.Core.IdMap.IdMapEntry
            {
                SitecoreItemId = related, OptimizelyKey = "abc123", ContentType = "SitecoreProduct",
                SourcePath = "/x", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });

        await RunAsync(path);

        Assert.Equal(["cms://content/abc123"], Assert.IsAssignableFrom<IEnumerable<string>>(Assert.Single(_cms.Created).Properties["relatedProducts"]));
    }
}
