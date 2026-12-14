using Migrator.Core.Migration;
using Xunit;

namespace Migrator.Tests;

/// <summary>Sitecore colour codes and classes are matched to the CMS dropdown options.</summary>
public sealed class DropdownChoiceTests
{
    private static readonly string[] Choices = ["unset", "#000", "#00328F", "#fff", "#e8e8e8", "colour--white"];

    [Theory]
    [InlineData("#ffffff", "#fff")]
    [InlineData("#FFF", "#fff")]
    [InlineData("#00328f", "#00328F")]
    [InlineData("#000000", "#000")]
    [InlineData("#E8E8E8", "#e8e8e8")]
    [InlineData("colour--white", "colour--white")]
    [InlineData("Colour--White", "colour--white")]
    public void Matches_the_cms_option(string sitecore, string cms) =>
        Assert.Equal(cms, MigrationEngine.MatchChoice(sitecore, Choices));

    [Theory]
    [InlineData("#517D32")]
    [InlineData("#444")]
    [InlineData("theme--red")]
    public void No_option_gives_null(string sitecore) =>
        Assert.Null(MigrationEngine.MatchChoice(sitecore, Choices));
}
