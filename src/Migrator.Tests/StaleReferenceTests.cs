using Migrator.Core.Migration;
using Xunit;

namespace Migrator.Tests;

/// <summary>The CMS error for a link to a DAM file it does not know yet names the property in "errors[].field".</summary>
public sealed class StaleReferenceTests
{
    private const string Error = """Create content failed (400): {"title":"Bad Request","status":400,"detail":"The 'Button link' property references content that no longer exists.","errors":[{"detail":"The 'Button link' property references content that no longer exists.","field":"initialVersion.properties.buttonLink"}],"code":"InvalidModel"}""";

    [Fact]
    public void Finds_the_property_that_was_sent() =>
        Assert.Equal("buttonLink", MigrationEngine.StaleReferenceProperty(Error, new Dictionary<string, object?> { ["title"] = "x", ["buttonLink"] = new Dictionary<string, object?> { ["url"] = "cms://content/DamRawFileSource/1" } }));

    [Fact]
    public void Other_errors_and_unsent_properties_give_null()
    {
        Assert.Null(MigrationEngine.StaleReferenceProperty(Error, new Dictionary<string, object?> { ["title"] = "x" }));
        Assert.Null(MigrationEngine.StaleReferenceProperty("Referenced content 'x' does not exist", new Dictionary<string, object?> { ["buttonLink"] = "y" }));
    }
}
