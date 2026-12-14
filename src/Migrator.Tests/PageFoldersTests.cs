using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// 'Data blocks into page folders': customer stories sit in Sitecore buckets (2016/01/20/Westpac/Data). Their Data
/// blocks become shared blocks in a folder chain under the Shared Blocks folder given as the container, following
/// the Sitecore path; folders that already exist are reused, and pages are not touched.
/// </summary>
public sealed class PageFoldersTests : IDisposable
{
    private const string Root = "/sitecore/content/Ricoh/RA/home/customer-stories";
    private static readonly Guid BucketTemplate = Guid.Parse("8ED267B6-9B85-4CBF-83BF-7B26C0815F3C");
    private static readonly Guid StoryTemplate = Guid.Parse("844F7F29-1142-48D8-9918-82991A9E2391");
    private static readonly Guid PageDataTemplate = Guid.Parse("5A07F858-852F-4642-80C9-CF65DB3AED25");
    private static readonly Guid TextTemplate = Guid.NewGuid();

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new() { ListCreatedChildren = true };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private void AddStory(string datePath, string name, string displayName, params string[] texts)
    {
        var path = Root;
        foreach (var segment in datePath.Split('/'))
        {
            path += "/" + segment;
            if (_sitecore.Items.All(i => i.Path != path))
                _sitecore.AddItem(path, "Bucket", BucketTemplate, new());
        }

        var page = _sitecore.AddItem($"{path}/{name}", "Customer Story Page", StoryTemplate, new() { ["Title"] = displayName });
        _sitecore.Items[^1] = page with { DisplayName = displayName };
        _sitecore.AddItem($"{path}/{name}/Data", "Page Data", PageDataTemplate, new());
        foreach (var text in texts)
            _sitecore.AddItem($"{path}/{name}/Data/{text}", "Text", TextTemplate, new() { ["Text"] = $"<p>{text}</p>" });
    }

    private Task<MigrationRunResult> RunAsync(bool dryRun = false) =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = Root, OptimizelyTargetContainerKey = "stories", DataBlocksInPageFolders = true },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            DryRun = dryRun
        });

    private string KeyOf(OptimizelyCreateContentRequest created) => $"cms{_cms.Created.IndexOf(created) + 1}";

    private OptimizelyCreateContentRequest Folder(string name, string container) =>
        Assert.Single(_cms.Created, c => c.IsFolder && c.DisplayName == name && c.Container == container);

    [Fact]
    public async Task Data_blocks_go_into_a_folder_chain_that_follows_the_bucket_path()
    {
        _sitecore.AddItem(Root, "Listing Page", Guid.NewGuid(), new() { ["Title"] = "Customer stories" });
        AddStory("2016/01/20", "westpac", "Westpac", "Intro", "Quote");
        AddStory("2016/03/05", "acme", "Acme", "Intro");
        // "2016" was already made by hand in the CMS.
        _cms.ExistingChildren["stories"] = [new OptimizelyChildItem { Key = "f2016", ContentType = "SysContentFolder", DisplayName = "2016" }];

        var r = await RunAsync();

        Assert.DoesNotContain(r.Items, i => i.Status == MigrationItemStatus.Failed);
        Assert.DoesNotContain(_cms.Created, c => c.DisplayName == "2016");
        var westpac = Folder("Westpac", KeyOf(Folder("20", KeyOf(Folder("01", "f2016")))));
        var acme = Folder("Acme", KeyOf(Folder("05", KeyOf(Folder("03", "f2016")))));

        var texts = _cms.Created.Where(c => c.ContentType == "Text").ToList();
        Assert.Equal(3, texts.Count);
        Assert.All(texts.Where(t => t.DisplayName != "Intro" || t.Container == KeyOf(westpac)), t => Assert.Equal(KeyOf(westpac), t.Container));
        Assert.Contains(texts, t => t.DisplayName == "Intro" && t.Container == KeyOf(acme));

        // Pages, buckets and data folders are not created or updated.
        Assert.Equal(6, _cms.Created.Count(c => c.IsFolder)); // 01, 20, Westpac, 03, 05, Acme
        Assert.DoesNotContain(_cms.Created, c => !c.IsFolder && c.ContentType != "Text");
        Assert.Contains(r.Items, i => i.SitecorePath.EndsWith("/westpac") && i.Status == MigrationItemStatus.Skipped);
    }

    [Fact]
    public async Task Second_run_reuses_the_folders_and_the_blocks()
    {
        AddStory("2016/01/20", "westpac", "Westpac", "Intro");
        await RunAsync();
        var created = _cms.Created.Count;

        _cms.Updated.Clear();
        await RunAsync();

        Assert.Equal(created, _cms.Created.Count);
    }

    [Fact]
    public async Task Dry_run_names_the_folder_and_creates_nothing()
    {
        AddStory("2016/01/20", "westpac", "Westpac", "Intro");

        var r = await RunAsync(dryRun: true);

        Assert.Empty(_cms.Created);
        Assert.Contains(r.Items, i => i.Status == MigrationItemStatus.DryRun && i.Message!.Contains("Shared block in folder '2016/01/20/Westpac'"));
    }

    [Fact]
    public void Folder_names_use_display_names_and_decode_html()
    {
        var byPath = new Dictionary<string, SitecoreItemDto>(StringComparer.OrdinalIgnoreCase);
        var page = new SitecoreItemDto(Guid.NewGuid(), "/home/cloud/backup", "backup", "Backup &#38; Data Protection", Guid.NewGuid(), "Page", "en", new Dictionary<string, SitecoreFieldValue>(), []);
        byPath[page.Path] = page;

        Assert.Equal(["cloud", "Backup & Data Protection"], MigrationEngine.PageFolderNames("/home/cloud/backup/Data", "/home", byPath));
        Assert.Empty(MigrationEngine.PageFolderNames("/home/Data", "/home", byPath));
    }
}
