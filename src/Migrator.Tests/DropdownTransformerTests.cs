using Migrator.Core.Models;
using Migrator.Core.Transforms;
using Xunit;

namespace Migrator.Tests;

public class DropdownTransformerTests
{
    private static FieldTransformContext Context(Func<Guid, Task<SitecoreItemDto?>> resolve) => new()
    {
        Item = new SitecoreItemDto(Guid.NewGuid(), "/x", "banner", "banner", Guid.NewGuid(), "Home Banner", "en", new Dictionary<string, SitecoreFieldValue>(), []),
        FieldMapping = new FieldMapping { Sitecore = "Theme Colour", Optimizely = "themeColour", Kind = "dropdown" },
        ResolveOptimizelyKey = _ => null,
        ResolveOrUploadMediaAsync = _ => Task.FromResult<string?>(null),
        ResolveItemAsync = resolve
    };

    private static SitecoreItemDto Lookup(Guid id, params (string Name, string? Value)[] fields)
    {
        var map = fields.ToDictionary(
            f => f.Name,
            f => new SitecoreFieldValue(f.Name, "Single-Line Text", f.Value, f.Value),
            StringComparer.OrdinalIgnoreCase);
        return new SitecoreItemDto(id, "/sitecore/content/Ricoh/Data/Theme Colours Folder/Red", "Red", "Ricoh Red", Guid.NewGuid(), "BackgroundColourStyle", "en", map, []);
    }

    [Fact]
    public async Task Droplink_uses_the_linked_items_css_class()
    {
        var id = Guid.NewGuid();
        var ctx = Context(g => Task.FromResult<SitecoreItemDto?>(g == id ? Lookup(id, ("CssClass", "theme--red"), ("Value", "ignored")) : null));

        var result = await new DropdownTransformer().TransformAsync(
            new SitecoreFieldValue("Theme Colour", "Droplink", id.ToString("B"), id.ToString("B")),
            ctx);

        Assert.Equal("theme--red", result);
    }

    [Fact]
    public async Task Droplink_uses_value_when_the_item_has_no_css_class()
    {
        var id = Guid.NewGuid();
        var ctx = Context(_ => Task.FromResult<SitecoreItemDto?>(Lookup(id, ("Value", "left"))));

        var result = await new DropdownTransformer().TransformAsync(
            new SitecoreFieldValue("Text Position", "Droplink", $"{{{id}}}", $"{{{id}}}"),
            ctx);

        Assert.Equal("left", result);
    }

    [Fact]
    public async Task Missing_lookup_item_leaves_the_dropdown_empty()
    {
        var ctx = Context(_ => Task.FromResult<SitecoreItemDto?>(null));

        var result = await new DropdownTransformer().TransformAsync(
            new SitecoreFieldValue("Theme Colour", "Droplink", Guid.NewGuid().ToString("B"), null),
            ctx);

        Assert.Null(result);
    }

    [Fact]
    public async Task Empty_droplink_leaves_the_dropdown_empty()
    {
        var ctx = Context(_ => throw new InvalidOperationException("should not load an item"));

        var result = await new DropdownTransformer().TransformAsync(
            new SitecoreFieldValue("Theme Colour", "Droplink", "", ""),
            ctx);

        Assert.Null(result);
    }
}
