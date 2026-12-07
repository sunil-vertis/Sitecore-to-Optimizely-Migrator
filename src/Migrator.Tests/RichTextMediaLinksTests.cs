using Migrator.Core.Models;
using Migrator.Core.Transforms;
using Xunit;

namespace Migrator.Tests;

public class RichTextMediaLinksTests
{
    private static readonly Guid Pdf = Guid.Parse("9c32bb1f-ff04-48c5-919f-76c6f2090dcc");

    [Theory]
    [InlineData("-/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx", true, null)]
    [InlineData("~/media/9C32BB1FFF0448C5919F76C6F2090DCC.ashx?la=en&hash=AB", true, null)]
    [InlineData("https://www.ricoh.com.au/-/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx", true, null)]
    [InlineData("/-/media/Files/PDF/RICOH%20Pro%208400S%20Brochure%20v10.pdf", false, "/sitecore/media library/Files/PDF/RICOH Pro 8400S Brochure v10")]
    [InlineData("-/media/Images/logo.ashx?h=10", false, "/sitecore/media library/Images/logo")]
    [InlineData("/products/pro-8400s", false, null)]
    public void Parses_media_urls(string url, bool isId, string? path)
    {
        var (id, p) = RichTextMediaLinks.Parse(url);
        Assert.Equal(isId ? Pdf : null, id);
        Assert.Equal(path, p);
    }

    private static FieldTransformContext Context(Dictionary<Guid, string> damUrls, List<Guid> ensured, bool rewrite = true, Dictionary<string, Guid>? byPath = null) => new()
    {
        Item = new SitecoreItemDto(Guid.NewGuid(), "/x", "x", "x", Guid.NewGuid(), "Text", "en", new Dictionary<string, SitecoreFieldValue>(), []),
        FieldMapping = new FieldMapping { Sitecore = "Text", Optimizely = "text", Kind = "richText" },
        ResolveOptimizelyKey = _ => null,
        ResolveOrUploadMediaAsync = id => { ensured.Add(id); damUrls.TryAdd(id, $"https://dam.example/{id:N}.pdf"); return Task.FromResult<string?>("graph://cmp/x"); },
        ResolveMediaUrl = id => damUrls.GetValueOrDefault(id),
        RewriteRichTextMediaLinks = rewrite,
        ResolveMediaIdByPathAsync = path => Task.FromResult(byPath is not null && byPath.TryGetValue(path, out var g) ? g : (Guid?)null)
    };

    [Fact]
    public async Task Media_links_point_to_the_DAM_and_the_media_is_put_in_the_DAM_first()
    {
        var ensured = new List<Guid>();
        var html = """<p><a href="-/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx" class="btn">Download PDF brochure</a> <a href='/about'>About</a></p>""";

        var result = await RichTextMediaLinks.RewriteAsync(html, Context(new(), ensured));

        Assert.Equal([Pdf], ensured);
        Assert.Equal($"""<p><a href="https://dam.example/{Pdf:N}.pdf" class="btn">Download PDF brochure</a> <a href='/about'>About</a></p>""", result);
    }

    [Fact]
    public async Task Same_media_used_twice_is_resolved_once_and_both_links_change()
    {
        var ensured = new List<Guid>();
        var html = """<img src="~/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx?h=1"/><a href="~/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx?h=1">x</a>""";

        var result = await RichTextMediaLinks.RewriteAsync(html, Context(new(), ensured));

        Assert.Single(ensured);
        Assert.DoesNotContain("/media/", result);
    }

    [Fact]
    public async Task Path_based_links_are_resolved_through_Sitecore()
    {
        var ensured = new List<Guid>();
        var byPath = new Dictionary<string, Guid> { ["/sitecore/media library/Files/brochure"] = Pdf };

        var result = await RichTextMediaLinks.RewriteAsync("""<a href="/-/media/Files/brochure.pdf">b</a>""", Context(new(), ensured, byPath: byPath));

        Assert.Equal($"""<a href="https://dam.example/{Pdf:N}.pdf">b</a>""", result);
    }

    [Fact]
    public async Task Unresolvable_links_and_DAM_off_leave_the_html_unchanged()
    {
        const string unknownPath = """<a href="/-/media/Files/missing.pdf">m</a>""";
        Assert.Equal(unknownPath, await RichTextMediaLinks.RewriteAsync(unknownPath, Context(new(), [])));

        const string withId = """<a href="-/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx">b</a>""";
        var ensured = new List<Guid>();
        Assert.Equal(withId, await RichTextMediaLinks.RewriteAsync(withId, Context(new(), ensured, rewrite: false)));
        Assert.Empty(ensured);
    }

    [Fact]
    public async Task Dry_run_without_a_DAM_url_keeps_the_link()
    {
        var ctx = new FieldTransformContext
        {
            Item = new SitecoreItemDto(Guid.NewGuid(), "/x", "x", "x", Guid.NewGuid(), "Text", "en", new Dictionary<string, SitecoreFieldValue>(), []),
            FieldMapping = new FieldMapping(),
            ResolveOptimizelyKey = _ => null,
            ResolveOrUploadMediaAsync = _ => Task.FromResult<string?>(null),
            ResolveMediaUrl = _ => null,
            RewriteRichTextMediaLinks = true
        };
        const string html = """<a href="-/media/9c32bb1fff0448c5919f76c6f2090dcc.ashx">b</a>""";

        Assert.Equal(html, await RichTextMediaLinks.RewriteAsync(html, ctx));
    }
}
