using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>Media library folders have no file: they are skipped, not downloaded (which gave a 404 "Failed").</summary>
public sealed class MediaFolderSkipTests
{
    private static SitecoreItemDto Item(string template) =>
        new(Guid.NewGuid(), "/sitecore/media library/x", "x", "x", Guid.NewGuid(), template, "en",
            new Dictionary<string, SitecoreFieldValue>(), [], IsMediaItem: true);

    [Theory]
    [InlineData("Media folder", true)]
    [InlineData("Node", true)]
    [InlineData("Folder", true)]
    [InlineData("Pdf", false)]
    [InlineData("Jpeg", false)]
    [InlineData("Image", false)]
    [InlineData("File", false)]
    public void Folder_templates_are_recognised(string template, bool isFolder) =>
        Assert.Equal(isFolder, MigrationEngine.IsMediaFolder(Item(template)));
}
