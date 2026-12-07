using System.Text.Json;
using Microsoft.Data.Sqlite;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// The reported case: a product page whose layout shows a Text component (local datasource
/// "Data/Text 1") with a "Download PDF brochure" link to a Sitecore media item.
/// </summary>
public sealed class PageLayoutMigrationTests : IDisposable
{
    private const string PagePath = "/sitecore/content/Ricoh/MVP/home/Products/Pro 8400S";
    private static readonly Guid PageTemplate = Guid.Parse("f9d3ec11-3375-4e1e-8bfc-aa6137ac5375");
    private static readonly Guid TextTemplate = Guid.Parse("b8f5894c-b493-4016-bf78-4090b0a2fd16");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeDam _dam = new();
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();
    private readonly SitecoreItemDto _pdf;

    public PageLayoutMigrationTests()
    {
        _pdf = _sitecore.AddMedia("/sitecore/media library/ALL REGIONAL/Files/PDF/Cut_Sheet/RICOH Pro 8400S Brochure v10");

        var layout =
            $$"""
            <r xmlns:p="p" xmlns:s="s" p:p="1"><d id="{{SitecoreLayout.DefaultDeviceId}}">
              <r uid="{00000000-0000-0000-0000-000000000001}" p:before="*" s:ds="local:/Data/Text 2" s:ph="main" />
              <r uid="{00000000-0000-0000-0000-000000000002}" s:ds="local:/Data/Link List" s:ph="main" />
              <r uid="{00000000-0000-0000-0000-000000000003}" s:ds="local:/Data/Text 1" s:ph="main" />
              <r uid="{00000000-0000-0000-0000-000000000004}" s:id="{4759D138-30D2-405F-9D65-91B24F85DF73}" s:ph="main" />
            </d></r>
            """;
        _sitecore.AddItem(PagePath, "Mvp Product Page", PageTemplate, new()
        {
            ["Title"] = "Pro 8400S",
            ["Content"] = $"""<p>See <a href="-/media/{_pdf.Id:N}.ashx">the brochure</a>.</p>""",
            ["__Final Renderings"] = layout
        });
        _sitecore.AddItem(PagePath + "/Data", "Page Data", Guid.NewGuid(), new());
        _sitecore.AddItem(PagePath + "/Data/Text 1", "Text", TextTemplate, new()
        {
            ["Text"] = $"""<p><a href="-/media/{_pdf.Id:N}.ashx" class="btn">Download PDF brochure</a></p>"""
        });
        _sitecore.AddItem(PagePath + "/Data/Text 2", "Text", TextTemplate, new() { ["Text"] = "<p>Intro</p>" });
        _sitecore.AddItem(PagePath + "/Data/Link List", "Link List", Guid.NewGuid(), new());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms, dam: _dam).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = PagePath, OptimizelyTargetContainerKey = "container" },
            Mapping = new MappingConfig
            {
                Types =
                [
                    new TypeMapping
                    {
                        SitecoreTemplateId = PageTemplate.ToString("B"), SitecoreTemplateName = "Product Page",
                        OptimizelyContentType = "MvpProductPage", CreateAs = "page", LayoutContentArea = "MainContent",
                        IgnoreFields = ["__Final Renderings"],
                        Fields =
                        [
                            new FieldMapping { Sitecore = "Title", Optimizely = "title", Kind = "string" },
                            new FieldMapping { Sitecore = "Content", Optimizely = "content", Kind = "richText" }
                        ]
                    },
                    new TypeMapping
                    {
                        SitecoreTemplateId = TextTemplate.ToString("B"), SitecoreTemplateName = "Text",
                        OptimizelyContentType = "Text", CreateAs = "component",
                        Fields = [new FieldMapping { Sitecore = "Text", Optimizely = "text", Kind = "richText" }]
                    }
                ]
            },
            IdMapDatabasePath = _dbPath,
            DryRun = dryRun,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    private static string Json(object? o) => JsonSerializer.Serialize(o);

    [Fact]
    public async Task Page_gets_its_Text_components_inline_in_MainContent_in_page_order()
    {
        var r = await RunAsync();

        var page = Assert.Single(_cms.Created);
        Assert.Equal("MvpProductPage", page.ContentType);
        var area = Assert.IsAssignableFrom<IEnumerable<object>>(page.Properties["MainContent"]).ToList();
        Assert.Equal(2, area.Count);

        var json = Json(area);
        using var doc = JsonDocument.Parse(json);
        var first = doc.RootElement[0];
        var second = doc.RootElement[1];
        Assert.Equal("Text", first.GetProperty("contentType").GetString());
        Assert.Equal("Text 2", first.GetProperty("displayName").GetString());
        Assert.Equal("<p>Intro</p>", first.GetProperty("properties").GetProperty("text").GetProperty("value").GetProperty("html").GetString());
        Assert.Equal("Text 1", second.GetProperty("displayName").GetString());

        var pageResult = r.Items.Single(i => i.SitecorePath == PagePath);
        Assert.Contains("MainContent: 2 component(s) [Text 2, Text 1]", pageResult.Message);
        Assert.Contains("not mapped, left out: Link List (Link List)", pageResult.Message);
    }

    [Fact]
    public async Task Brochure_link_points_to_the_DAM_file_and_the_PDF_is_uploaded_once()
    {
        await RunAsync();

        var asset = Assert.Single(_dam.AssetsWithGuid(_pdf.Id));
        Assert.Equal(1, _dam.Uploads);
        var damUrl = $"https://dam.example/{asset.Id}";

        var page = Assert.Single(_cms.Created);
        var html = HtmlValues(JsonDocument.Parse(Json(page.Properties)).RootElement).ToList();
        Assert.All(html, h => Assert.DoesNotContain("/media/", h));
        Assert.Contains(html, h => h.Contains($"""<a href="{damUrl}" class="btn">Download PDF brochure</a>""")); // inside Text 1
        Assert.Contains(html, h => h.Contains($"""<a href="{damUrl}">the brochure</a>"""));                      // page Content
    }

    private static IEnumerable<string> HtmlValues(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name == "html" && p.Value.ValueKind == JsonValueKind.String)
                    yield return p.Value.GetString()!;
                foreach (var h in HtmlValues(p.Value))
                    yield return h;
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in e.EnumerateArray())
                foreach (var h in HtmlValues(x))
                    yield return h;
        }
    }

    [Fact]
    public async Task Text_items_used_on_the_page_are_not_created_separately()
    {
        var r = await RunAsync();

        Assert.Single(_cms.Created);
        Assert.All(
            r.Items.Where(i => i.TemplateName == "Text"),
            i => Assert.Equal($"Placed inline on page {PagePath}", i.Message));
    }

    [Fact]
    public async Task Dry_run_reports_the_layout_and_writes_nothing()
    {
        var r = await RunAsync(dryRun: true);

        Assert.Empty(_cms.Created);
        Assert.Equal(0, _dam.Uploads);
        Assert.Contains("MainContent: 2 component(s) [Text 2, Text 1]", r.Items.Single(i => i.SitecorePath == PagePath).Message);
    }

    [Fact]
    public async Task Rerun_does_not_upload_the_PDF_again()
    {
        await RunAsync();
        await RunAsync();

        Assert.Equal(1, _dam.Uploads);
        Assert.Single(_cms.Created); // page already mapped: skipped without overwrite
    }
}
