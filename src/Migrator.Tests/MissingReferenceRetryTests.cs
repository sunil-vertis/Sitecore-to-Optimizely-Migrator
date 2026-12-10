using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// The CMS can reject a DAM image it does not know ("Referenced content 'cms://content/DamImageSource/…' does not exist"),
/// which used to fail the whole page or block. The item is now saved again without that reference.
/// </summary>
public sealed class MissingReferenceRetryTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/Data/Image Galleries";
    private static readonly Guid ImageTemplate = Guid.Parse("e5b00003-6eaf-47f4-aa72-58ca1dc4474f");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly FakeDam _dam = new();

    public MissingReferenceRetryTests()
    {
        var photo = _sitecore.AddMedia("/sitecore/media library/Images/photo", mimeType: "image/jpeg");
        _sitecore.AddItem(Root, "Gallery Image", ImageTemplate, new()
        {
            ["Title"] = "IT services",
            ["ImageLink"] = $"""<link linktype="media" id="{photo.Id.ToString("B").ToUpperInvariant()}" />"""
        });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(IOptimizelyClient cms) =>
        new MigrationEngine(_sitecore, cms, dam: _dam) { DamIndexWait = TimeSpan.Zero }.RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "c" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = false,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId }
        });

    [Fact]
    public async Task Item_is_created_without_the_image_the_CMS_rejects()
    {
        var cms = new RejectingCms(rejectDamImages: true);

        var r = await RunAsync(cms);

        var item = Assert.Single(r.Items, i => i.TemplateName == "Gallery Image" && i.Status == MigrationItemStatus.Created);
        Assert.Contains("Left out references the CMS still did not have after 4 wait(s)", item.Message);
        // Pass C sends the image again later in the run (here the CMS takes it by then).
        Assert.Contains(r.Items, i => i.TemplateName == "Gallery Image" && i.Message!.StartsWith("Patched references"));
        Assert.Equal(1 + 4 + 1, cms.Attempts); // first try, 4 waits, then saved without the image
        var block = Assert.Single(cms.Created, c => c.ContentType == "GalleryImageItem");
        Assert.Equal("IT services", block.Properties["title"]);
        Assert.Null(block.Properties["images"]);
    }

    [Fact]
    public async Task New_DAM_image_is_sent_again_until_the_CMS_knows_it()
    {
        var cms = new RejectingCms(rejectDamImages: true, rejectTimes: 2); // still indexing for two tries

        var r = await RunAsync(cms);

        var item = Assert.Single(r.Items, i => i.TemplateName == "Gallery Image");
        Assert.Equal(MigrationItemStatus.Created, item.Status);
        Assert.DoesNotContain("Left out", item.Message);
        var block = Assert.Single(cms.Created, c => c.ContentType == "GalleryImageItem");
        Assert.StartsWith("cms://content/DamImageSource/", Assert.IsType<string>(block.Properties["images"]));
        Assert.Equal(3, cms.Attempts);
    }

    [Fact]
    public async Task Other_CMS_errors_still_fail_the_item()
    {
        var cms = new RejectingCms(rejectDamImages: false);

        var r = await RunAsync(cms);

        var item = Assert.Single(r.Items, i => i.TemplateName == "Gallery Image");
        Assert.Equal(MigrationItemStatus.Failed, item.Status);
        Assert.Empty(cms.Created);
    }

    [Fact]
    public async Task Property_the_CMS_type_does_not_have_is_left_out_and_the_item_is_saved()
    {
        var cms = new RejectingCms(rejectDamImages: false, undefinedProperty: "title");

        var r = await RunAsync(cms);

        var item = Assert.Single(r.Items, i => i.TemplateName == "Gallery Image" && i.Status == MigrationItemStatus.Created);
        Assert.DoesNotContain(r.Items, i => i.Message!.StartsWith("Patched") && i.Message.Contains("title"));
        Assert.Equal(MigrationItemStatus.Created, item.Status);
        Assert.Contains("the CMS content type does not have this property", item.Message);
        Assert.DoesNotContain("title", Assert.Single(cms.Created, c => c.ContentType == "GalleryImageItem").Properties.Keys);
    }

    /// <summary>CMS that rejects DAM image references, or every save, the way the REST API reports it.</summary>
    private sealed class RejectingCms(bool rejectDamImages, int rejectTimes = int.MaxValue, string? undefinedProperty = null) : IOptimizelyClient
    {
        public List<OptimizelyCreateContentRequest> Created { get; } = [];
        public int Attempts { get; private set; }
        public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<OptimizelyContentResult> CreateContentAsync(OptimizelyCreateContentRequest request, CancellationToken cancellationToken = default)
        {
            if (!request.IsFolder)
            {
                Attempts++;
                if (undefinedProperty is not null)
                {
                    if (request.Properties.ContainsKey(undefinedProperty))
                        throw new InvalidOperationException($$"""Create content failed (400): {"detail":"Property '{{undefinedProperty}}' is not defined on content type 'GalleryImageItem'"}""");
                }
                else if (!rejectDamImages)
                    throw new InvalidOperationException("""Create content failed (400): {"detail":"Property 'x' is not defined on content type 'GalleryImageItem'"}""");

                var dam = request.Properties.Values.OfType<string>().FirstOrDefault(v => v.StartsWith("cms://content/DamImageSource/"));
                if (dam is not null && Attempts <= rejectTimes)
                    throw new InvalidOperationException($$"""Create content failed (400): {"detail":"Referenced content '{{dam}}' does not exist.","errors":[{"detail":"Referenced content '{{dam}}' does not exist.","field":"initialVersion.properties.images.value"}]}""");
            }

            Created.Add(request);
            return Task.FromResult(new OptimizelyContentResult { Key = $"cms{Created.Count}", ContentType = request.ContentType });
        }

        public Task<OptimizelyContentResult> UpdateContentAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OptimizelyContentResult { Key = contentKey });

        public Task<OptimizelyMediaUploadResult> UploadMediaAsync(string fileName, string contentType, byte[] data, string containerKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("media must go to the DAM");
    }
}
