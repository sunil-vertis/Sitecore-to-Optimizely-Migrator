using Microsoft.Data.Sqlite;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// relatedProducts, accessories, supplies, filters… are CMS lists of content items, which take
/// [{ "reference": "cms://content/&lt;key&gt;" }]. Plain "cms://content/&lt;key&gt;" strings were rejected
/// with 400 "Could not read value as Content component. Expected object."
/// </summary>
public sealed class ContentListFieldTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/Knowledge/Data/Commerce Items/Office Printing Solutions/MFP black and white";
    private static readonly Guid KnowledgeProduct = Guid.Parse("1c1d17e9-963c-4e54-8c49-35d1dc8d4200");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();
    private readonly RecordingCms _cms = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private static MappingConfig Shipped() =>
        MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json")));

    [Fact]
    public async Task Related_products_are_sent_as_content_list_items()
    {
        var migrated = Guid.NewGuid();
        var notMigrated = Guid.NewGuid();
        var path = Root + "/407308";
        _sitecore.AddItem(path, "SitecoreProduct", KnowledgeProduct, new()
        {
            ["ModelDisplayName"] = "IM 2500",
            ["RelatedProducts"] = $"{migrated:B}|{notMigrated:B}"
        });
        using (var store = new IdMapStore(_dbPath))
            store.Upsert(new IdMapEntry
            {
                SitecoreItemId = migrated, OptimizelyKey = "abc123", ContentType = "SitecoreProduct",
                SourcePath = "/x", TargetPath = "", UpdatedAt = DateTimeOffset.UtcNow
            });

        var r = await new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = path, SingleItemOnly = true, OptimizelyTargetContainerKey = "container" },
            Mapping = Shipped(),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

        Assert.Equal(MigrationItemStatus.Created, r.Items.Single(i => i.SitecorePath == path).Status);
        var related = Assert.IsAssignableFrom<IEnumerable<object>>(Assert.Single(_cms.Created).Properties["relatedProducts"]).ToList();
        var item = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(Assert.Single(related));
        Assert.Equal("cms://content/abc123", item["reference"]);
    }

    [Fact]
    public void No_shipped_field_sends_plain_references_to_a_content_list()
    {
        // Lists of content items need contentArea. Every field below is a CMS list of plain Content
        // References (array[contentReference]), checked against the CMS type definitions.
        string[] plainReferenceLists =
        [
            "LatestNewsEventsList.newsFolderLocation", "FeaturedProduct.Products", "RecommendedProducts.products",
            "RecommendedResources.articles", "RecommendedResources.articleSources", "RecommendedResources.filterByMetatags",
            "FeaturedArticles.leftColumnArticles", "FeaturedArticles.leftColumnMetaTagFilter",
            "FeaturedArticles.rightColumnArticles", "FeaturedArticles.rightColumnMetaTagFilter",
            "ArticleListingConfiguration.containerMetaTagFolder", "CarouselMultiWithArticles.filterByMetatags",
            "RelatedArticleList.contentMetaTagFilter"
        ];
        Assert.Equal(plainReferenceLists.Order(),
            Shipped().Types
                .SelectMany(t => t.Fields.Where(f => f.Kind == "contentReferenceList").Select(f => $"{t.OptimizelyContentType}.{f.Optimizely}"))
                .Distinct().Order());
    }
}
