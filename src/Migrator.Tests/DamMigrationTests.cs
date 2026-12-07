using Microsoft.Data.Sqlite;
using Migrator.Core.IdMap;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

public sealed class DamMigrationTests : IDisposable
{
    private const string Brochures = "/sitecore/media library/ALL REGIONAL/Files/PDF/Products_Brochure/Cut_Sheet";
    private const string BrochuresFolder = "Sitecore Migration/ALL REGIONAL/Files/PDF/Products_Brochure/Cut_Sheet";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeDam _dam = new();
    private readonly FakeSitecore _sitecore = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private async Task<MigrationRunResult> RunAsync(
        bool dryRun = false,
        bool overwrite = false,
        bool mirror = true,
        string? dbPath = null,
        string sourcePath = "/sitecore/media library")
    {
        var options = new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings(),
            Optimizely = new OptimizelyConnectionSettings(),
            Paths = new PathSettings { SitecoreSourcePath = sourcePath },
            Mapping = new MappingConfig
            {
                Types = [new TypeMapping { SitecoreTemplateName = "Unused", OptimizelyContentType = "Unused" }]
            },
            IdMapDatabasePath = dbPath ?? _dbPath,
            DryRun = dryRun,
            OverwriteExisting = overwrite,
            UseDam = true,
            Dam = new DamConnectionSettings { FolderId = FakeDam.RootFolderId, MirrorSitecoreFolders = mirror }
        };

        var result = await new MigrationEngine(_sitecore, new NoCms(), dam: _dam).RunAsync(options);
        Assert.Empty(result.ValidationErrors);
        return result;
    }

    private static MigrationItemResult Only(MigrationRunResult r) => Assert.Single(r.Items);

    [Fact]
    public async Task First_run_uploads_into_the_mirrored_folder_with_both_fields()
    {
        var item = _sitecore.AddMedia($"{Brochures}/RICOH_Pro_8300s_Brochure");

        var r = await RunAsync();

        Assert.Equal(MigrationItemStatus.Created, Only(r).Status);
        var asset = Assert.Single(_dam.Assets.Values);
        Assert.Equal(BrochuresFolder, _dam.PathOf(asset.FolderId));
        Assert.Equal(item.Path, asset.Fields[FakeDam.PathFieldId]);
        Assert.Equal(item.Id.ToString("B").ToUpperInvariant(), asset.Fields[FakeDam.GuidFieldId]);
        Assert.Equal(0, _dam.Moves);
    }

    [Fact]
    public async Task Second_run_skips_everything_and_creates_nothing()
    {
        _sitecore.AddMedia($"{Brochures}/a");
        _sitecore.AddMedia($"{Brochures}/b");
        _sitecore.AddMedia("/sitecore/media library/RA/Images/logo");
        await RunAsync();
        var (uploads, folders, writes) = (_dam.Uploads, _dam.FoldersCreated, _dam.FieldWrites);

        var r = await RunAsync();

        Assert.All(r.Items, i => Assert.Equal(MigrationItemStatus.Skipped, i.Status));
        Assert.Equal(uploads, _dam.Uploads);
        Assert.Equal(folders, _dam.FoldersCreated);
        Assert.Equal(writes, _dam.FieldWrites);
        Assert.Equal(0, _dam.Moves);
    }

    [Fact]
    public async Task Items_in_the_same_Sitecore_folder_share_one_DAM_folder()
    {
        _sitecore.AddMedia($"{Brochures}/a");
        _sitecore.AddMedia($"{Brochures}/b");

        await RunAsync();

        Assert.Single(_dam.Assets.Values.Select(a => a.FolderId).Distinct());
        Assert.Equal(5, _dam.FoldersCreated); // ALL REGIONAL, Files, PDF, Products_Brochure, Cut_Sheet
        Assert.Equal(_dam.Folders.Count, _dam.Folders.Select(f => (f.ParentFolderId, f.Name.ToUpperInvariant())).Distinct().Count());
    }

    [Fact]
    public async Task Lost_ID_map_does_not_cause_a_second_upload()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        await RunAsync();

        // Different machine / deleted idmap.db: the asset is found again by its Sitecore GUID.
        var otherDb = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
        try
        {
            var r = await RunAsync(dbPath: otherDb);

            Assert.Equal(1, _dam.Uploads);
            Assert.Single(_dam.AssetsWithGuid(item.Id));
            Assert.Equal(MigrationItemStatus.Updated, Only(r).Status);
            Assert.Contains("found in DAM by Sitecore GUID", Only(r).Message);
            Assert.Equal(1, _dam.FieldWrites); // only the first run's write: fields already right
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(otherDb);
        }
    }

    [Fact]
    public async Task Asset_uploaded_by_someone_else_is_reused_and_moved_into_its_folder()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        var existing = _dam.AddAsset(item.Id, FakeDam.RootFolderId, item.Path);

        var r = await RunAsync();

        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(0, _sitecore.Downloads);
        Assert.Equal(BrochuresFolder, _dam.PathOf(existing.FolderId));
        Assert.Equal(MigrationItemStatus.Updated, Only(r).Status);
        Assert.Equal(existing.Id, Only(r).OptimizelyKey);
    }

    [Fact]
    public async Task Asset_already_in_the_right_folder_is_reused_without_changes()
    {
        var item = _sitecore.AddMedia("/sitecore/media library/RA/Files/PDFs/x");
        var ra = _dam.AddFolder("RA", FakeDam.RootFolderId);
        var files = _dam.AddFolder("Files", ra.Id);
        var pdfs = _dam.AddFolder("PDFs", files.Id);
        _dam.AddAsset(item.Id, pdfs.Id, item.Path);

        await RunAsync();

        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(0, _dam.Moves);
        Assert.Equal(0, _dam.FoldersCreated);
        Assert.Equal(0, _dam.FieldWrites);
    }

    [Fact]
    public async Task Entry_from_before_folder_mirroring_is_moved_once()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        var asset = _dam.AddAsset(item.Id, FakeDam.RootFolderId, item.Path);
        using (var idMap = new IdMapStore(_dbPath))
        {
            idMap.UpsertDamAsset(new DamAssetEntry
            {
                SitecoreItemId = item.Id, AssetId = asset.Id, AssetType = "raw_file",
                SitecorePath = item.Path, FieldsSet = true, FolderId = null, UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        var first = await RunAsync();
        var second = await RunAsync();

        Assert.Equal(MigrationItemStatus.Updated, Only(first).Status);
        Assert.Contains("moved to", Only(first).Message);
        Assert.Equal(MigrationItemStatus.Skipped, Only(second).Status);
        Assert.Equal(1, _dam.Moves);
        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(BrochuresFolder, _dam.PathOf(asset.FolderId));
    }

    [Fact]
    public async Task Asset_deleted_in_the_DAM_is_uploaded_again_once()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        using (var idMap = new IdMapStore(_dbPath))
        {
            idMap.UpsertDamAsset(new DamAssetEntry
            {
                SitecoreItemId = item.Id, AssetId = "deleted-asset", AssetType = "raw_file",
                SitecorePath = item.Path, FieldsSet = true, FolderId = null, UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        var r = await RunAsync();

        Assert.Equal(MigrationItemStatus.Created, Only(r).Status);
        Assert.Equal(1, _dam.Uploads);
        Assert.Single(_dam.AssetsWithGuid(item.Id));
        Assert.Contains("no longer existed", Only(r).Message);
    }

    [Fact]
    public async Task Files_deleted_in_the_DAM_after_a_run_are_uploaded_again_into_their_folder()
    {
        // The reported case: folders stay, files were deleted in the DAM, the ID map still lists them.
        var a = _sitecore.AddMedia($"{Brochures}/a");
        var b = _sitecore.AddMedia($"{Brochures}/b");
        await RunAsync();
        var folderCount = _dam.Folders.Count;
        _dam.Assets.Clear();

        var r = await RunAsync();

        Assert.All(r.Items, i => Assert.Equal(MigrationItemStatus.Created, i.Status));
        Assert.All(r.Items, i => Assert.Contains("no longer existed", i.Message));
        Assert.Equal(4, _dam.Uploads);
        Assert.Equal(folderCount, _dam.Folders.Count); // folders reused, none duplicated
        foreach (var item in new[] { a, b })
            Assert.Equal(BrochuresFolder, _dam.PathOf(Assert.Single(_dam.AssetsWithGuid(item.Id)).FolderId));

        var third = await RunAsync();
        Assert.All(third.Items, i => Assert.Equal(MigrationItemStatus.Skipped, i.Status));
        Assert.Equal(4, _dam.Uploads);
    }

    [Fact]
    public async Task Asset_moved_by_hand_in_the_DAM_is_put_back_in_its_folder()
    {
        _sitecore.AddMedia($"{Brochures}/a");
        await RunAsync();
        var asset = Assert.Single(_dam.Assets.Values);
        asset.FolderId = FakeDam.RootFolderId;

        var r = await RunAsync();

        Assert.Equal(MigrationItemStatus.Updated, Only(r).Status);
        Assert.Equal(BrochuresFolder, _dam.PathOf(asset.FolderId));
        Assert.Equal(1, _dam.Uploads);
    }

    [Fact]
    public async Task Existing_duplicates_are_reported_and_no_new_copy_is_made()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        var older = _dam.AddAsset(item.Id, FakeDam.RootFolderId, item.Path, createdAt: DateTimeOffset.UtcNow.AddDays(-2));
        _dam.AddAsset(item.Id, FakeDam.RootFolderId, item.Path, createdAt: DateTimeOffset.UtcNow.AddDays(-1));

        var r = await RunAsync();

        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(2, _dam.AssetsWithGuid(item.Id).Count);
        Assert.Equal(older.Id, Only(r).OptimizelyKey);
        Assert.Contains("DAM already had 2 assets", Only(r).Message);
    }

    [Fact]
    public async Task Search_hits_with_a_different_GUID_are_not_reused()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        var lookalike = Guid.Parse(item.Id.ToString("D")[..8] + "-0000-0000-0000-000000000000");
        _dam.AddAsset(lookalike, FakeDam.RootFolderId, "/sitecore/media library/other");
        _dam.FuzzySearch = true;

        var r = await RunAsync();

        Assert.Equal(MigrationItemStatus.Created, Only(r).Status);
        Assert.Equal(1, _dam.Uploads);
    }

    [Fact]
    public async Task GUID_stored_in_another_format_is_still_found()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        _dam.AddAsset(item.Id, FakeDam.RootFolderId, item.Path, guidText: item.Id.ToString("D"));

        await RunAsync();

        Assert.Equal(0, _dam.Uploads);
        Assert.Equal(item.Id.ToString("B").ToUpperInvariant(), Assert.Single(_dam.AssetsWithGuid(item.Id)).Fields[FakeDam.GuidFieldId]);
    }

    [Fact]
    public async Task Dry_run_writes_nothing_and_says_what_would_be_reused()
    {
        var reused = _sitecore.AddMedia($"{Brochures}/a");
        _sitecore.AddMedia($"{Brochures}/b");
        _dam.AddAsset(reused.Id, FakeDam.RootFolderId, reused.Path);
        var assetsBefore = _dam.Assets.Count;

        var r = await RunAsync(dryRun: true);

        Assert.All(r.Items, i => Assert.Equal(MigrationItemStatus.DryRun, i.Status));
        Assert.Contains(r.Items, i => i.Message!.Contains("would reuse it, not upload"));
        Assert.Contains(r.Items, i => i.Message!.Contains("Dry-run DAM upload") && i.Message.Contains("ALL REGIONAL/Files/PDF/Products_Brochure/Cut_Sheet"));
        Assert.Equal(assetsBefore, _dam.Assets.Count);
        Assert.Equal(0, _dam.FoldersCreated + _dam.Moves + _dam.FieldWrites + _dam.Uploads);
    }

    [Fact]
    public async Task Without_mirroring_assets_go_into_the_configured_folder()
    {
        _sitecore.AddMedia($"{Brochures}/a");

        await RunAsync(mirror: false);

        Assert.Equal(FakeDam.RootFolderId, Assert.Single(_dam.Assets.Values).FolderId);
        Assert.Equal(0, _dam.FoldersCreated);
    }

    [Fact]
    public async Task Overwrite_rewrites_fields_but_never_uploads_again()
    {
        _sitecore.AddMedia($"{Brochures}/a");
        await RunAsync();

        var r = await RunAsync(overwrite: true);

        Assert.Equal(1, _dam.Uploads);
        Assert.Equal(2, _dam.FieldWrites);
        Assert.Equal(MigrationItemStatus.Updated, Only(r).Status);
    }

    [Fact]
    public async Task Failed_field_write_is_retried_next_run_without_a_second_upload()
    {
        var item = _sitecore.AddMedia($"{Brochures}/a");
        _dam.FailNextFieldWrites = 1;

        var first = await RunAsync();
        var second = await RunAsync();

        Assert.Equal(MigrationItemStatus.Failed, Only(first).Status);
        Assert.Equal(MigrationItemStatus.Updated, Only(second).Status);
        Assert.Equal(1, _dam.Uploads);
        Assert.Equal(item.Path, Assert.Single(_dam.AssetsWithGuid(item.Id)).Fields[FakeDam.PathFieldId]);
    }

    [Fact]
    public async Task Moved_Sitecore_item_follows_to_its_new_folder()
    {
        var id = Guid.NewGuid();
        _sitecore.AddMedia($"{Brochures}/a", id);
        await RunAsync();

        _sitecore.Items.Clear();
        _sitecore.AddMedia("/sitecore/media library/RA/Files/a", id);
        var r = await RunAsync();

        var asset = Assert.Single(_dam.Assets.Values);
        Assert.Equal("Sitecore Migration/RA/Files", _dam.PathOf(asset.FolderId));
        Assert.Equal("/sitecore/media library/RA/Files/a", asset.Fields[FakeDam.PathFieldId]);
        Assert.Equal(MigrationItemStatus.Updated, Only(r).Status);
        Assert.Equal(1, _dam.Uploads);
    }

    [Fact]
    public void Old_ID_map_database_gets_the_folder_column()
    {
        using (var c = new SqliteConnection($"Data Source={_dbPath}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE DamAssets (SitecoreItemId TEXT PRIMARY KEY, AssetId TEXT NOT NULL, AssetType TEXT NOT NULL,
                    Url TEXT NULL, SitecorePath TEXT NOT NULL, FieldsSet INTEGER NOT NULL DEFAULT 0, UpdatedAt TEXT NOT NULL);
                INSERT INTO DamAssets VALUES ('6f2c1a52-1111-4222-8333-944455556666', 'a1', 'raw_file', NULL, '/p', 1, '2026-12-01T00:00:00+00:00');
                """;
            cmd.ExecuteNonQuery();
        }

        using var store = new IdMapStore(_dbPath);
        var entry = store.GetDamAsset(Guid.Parse("6f2c1a52-1111-4222-8333-944455556666"));

        Assert.NotNull(entry);
        Assert.Equal("a1", entry!.AssetId);
        Assert.Null(entry.FolderId);
    }
}
