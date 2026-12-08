using Migrator.Core.Models;
using Migrator.Core.Transforms;
using Xunit;

namespace Migrator.Tests;

public class MissingPageLinkTests
{
    private static readonly Guid HomeId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private static SitecoreItemDto Item(string path, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), path, "banner", "banner", Guid.NewGuid(), "Home Banner", "en", new Dictionary<string, SitecoreFieldValue>(), []);

    private static SitecoreItemDto Home() =>
        new(HomeId, "/sitecore/content/Ricoh/RA/home", "home", "Home", Guid.NewGuid(), "Home", "en", new Dictionary<string, SitecoreFieldValue>(), []);

    private static FieldTransformContext Context(
        string path,
        Func<Guid, SitecoreItemDto?>? items = null,
        Func<string, SitecoreItemDto?>? byPath = null,
        Func<Guid, string?>? keys = null) => new()
    {
        Item = Item(path),
        FieldMapping = new FieldMapping { Sitecore = "Button Link", Optimizely = "buttonLink", Kind = "link" },
        ResolveOptimizelyKey = keys ?? (id => id == HomeId ? "home-key" : null),
        ResolveOrUploadMediaAsync = _ => Task.FromResult<string?>(null),
        ResolveItemAsync = id => Task.FromResult(items?.Invoke(id)),
        ResolveItemByPathAsync = p => Task.FromResult(byPath?.Invoke(p))
    };

    [Fact]
    public async Task Missing_internal_page_links_to_the_site_home()
    {
        var missing = Guid.NewGuid();
        var ctx = Context(
            "/sitecore/content/Ricoh/RA/Data/Banners/Hero",
            items: _ => null,
            byPath: path => path == "/sitecore/content/Ricoh/RA/home" ? Home() : null);

        var result = await new LinkTransformer().TransformAsync(
            new SitecoreFieldValue("Button Link", "General Link",
                $"""<link linktype="internal" id="{missing:B}" url="/deleted-page" text="Learn more" />""",
                null),
            ctx);

        var link = Assert.IsType<Dictionary<string, object?>>(result);
        Assert.Equal("cms://content/home-key", link["url"]);
        Assert.Equal("home-key", link["contentKey"]);
        Assert.Equal("Learn more", link["text"]);
    }

    [Fact]
    public async Task Existing_internal_page_keeps_its_own_target()
    {
        var page = Guid.NewGuid();
        var ctx = Context(
            "/sitecore/content/Ricoh/RA/home/products",
            items: id => id == page ? Item("/sitecore/content/Ricoh/RA/home/products/a", page) : null,
            keys: id => id == page ? "product-key" : null);

        var result = await new LinkTransformer().TransformAsync(
            new SitecoreFieldValue("Button Link", "General Link",
                $"""<link linktype="internal" id="{page:B}" url="/products/a" text="Product" />""",
                null),
            ctx);

        var link = Assert.IsType<Dictionary<string, object?>>(result);
        Assert.Equal("product-key", link["contentKey"]);
        Assert.Equal("cms://content/product-key", link["url"]);
    }

    [Fact]
    public async Task Internal_link_with_only_an_id_keeps_the_public_path()
    {
        var page = Guid.NewGuid();
        var ctx = Context(
            "/sitecore/content/Ricoh/RA/Data/Banners/Hero",
            items: id => id == page ? Item("/sitecore/content/Ricoh/RA/home/products/a printer") : null,
            keys: _ => null);

        var result = await new LinkTransformer().TransformAsync(
            new SitecoreFieldValue("Button Link", "General Link",
                $"""<link linktype="internal" id="{page:B}" url="" text="" />""",
                null),
            ctx);

        var link = Assert.IsType<Dictionary<string, object?>>(result);
        Assert.Equal("/products/a-printer", link["url"]);
        Assert.False(link.ContainsKey("contentKey"));
    }

    [Fact]
    public async Task Missing_internal_url_link_uses_the_home_content_reference()
    {
        var ctx = Context(
            "/sitecore/content/Ricoh/MVP/home/Products/Pro",
            items: _ => null,
            byPath: path => path == "/sitecore/content/Ricoh/MVP/home" ? Home() : null);

        var result = await new UrlLinkTransformer().TransformAsync(
            new SitecoreFieldValue("Link", "General Link",
                $"""<link linktype="internal" id="{Guid.NewGuid():B}" url="/gone" />""",
                null),
            ctx);

        Assert.Equal("cms://content/home-key", result);
    }
}
