using Microsoft.Data.Sqlite;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Migration;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// 'All languages': one run migrates the main language (en), then adds the other languages that are both in Sitecore
/// and enabled in the CMS (th-TH) to the same CMS items, with only the localized properties.
/// </summary>
public sealed class AllLanguagesTests : IDisposable
{
    private const string Data = "/sitecore/content/RTH/home/about/Data";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"idmap-test-{Guid.NewGuid():N}.db");
    private readonly FakeSitecore _sitecore = new();
    private readonly RecordingCms _cms = new();
    private SitecoreItemDto _thai = null!;
    private SitecoreItemDto _englishOnly = null!;

    public AllLanguagesTests()
    {
        _sitecore.AddLanguages("en", "th-TH", "ko-KR");
        _sitecore.AddItem(Data, "Page Data", Guid.NewGuid(), new());
        _thai = _sitecore.AddItem($"{Data}/Intro", "Text", Guid.NewGuid(), new() { ["Text"] = "<p>Hello</p>" });
        _englishOnly = _sitecore.AddItem($"{Data}/Note", "Text", Guid.NewGuid(), new() { ["Text"] = "<p>Only English</p>" });
        _sitecore.Versions[(_thai.Id, "th-TH")] = new() { ["Text"] = "<p>สวัสดี</p>" };
        _cms.EnabledLocales.Add("th-TH");
        _cms.Schemas["Text"] = new OptimizelyTypeSchema
        {
            Key = "Text",
            Properties = { ["text"] = new OptimizelyPropertySchema { Type = "string", IsLocalized = true } }
        };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task<MigrationRunResult> RunAsync(bool dryRun = false, bool allLanguages = true, bool overwrite = false, string main = "en", string skip = "") =>
        new MigrationEngine(_sitecore, _cms).RunAsync(new MigrationOptions
        {
            Sitecore = new SitecoreConnectionSettings { Language = main },
            Optimizely = new OptimizelyConnectionSettings { Locale = main },
            Paths = new PathSettings { SitecoreSourcePath = Data, OptimizelyTargetContainerKey = "folder" },
            Mapping = MappingLoader.LoadFromFile(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"))),
            IdMapDatabasePath = _dbPath,
            OverwriteExisting = overwrite,
            PublishAfterSave = true,
            AllLanguages = allLanguages,
            SkipLanguages = MigrationOptions.ParseLanguages(skip),
            DryRun = dryRun
        });

    private string KeyOf(SitecoreItemDto item)
    {
        using var idMap = new IdMapStore(_dbPath);
        return idMap.GetOptimizelyKey(item.Id)!;
    }

    [Fact]
    public async Task Thai_version_is_added_to_the_item_english_created_and_published_in_thai()
    {
        var r = await RunAsync();

        Assert.Equal(2, _cms.Created.Count); // en creates both blocks, once
        var thai = Assert.Single(_cms.LanguageVersions);
        Assert.Equal((KeyOf(_thai), "th-TH"), (thai.Key, thai.Locale));
        Assert.Contains("สวัสดี", System.Text.Json.JsonSerializer.Serialize(thai.Properties["text"], new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Contains(_cms.Published, p => p == (KeyOf(_thai), "th-TH"));
        Assert.DoesNotContain(_cms.Published, p => p == (KeyOf(_englishOnly), "th-TH"));
        Assert.Contains(r.Items, i => i.SitecoreId == _thai.Id && i.Status == MigrationItemStatus.Updated && i.Message!.StartsWith("[th-TH]"));
        Assert.Empty(r.Items.Where(i => i.Status == MigrationItemStatus.Failed));
        Assert.Equal("en", _sitecore.Language); // back to the main language after the run
    }

    [Fact]
    public async Task Language_not_enabled_in_the_cms_is_left_out()
    {
        await RunAsync();

        Assert.DoesNotContain(_cms.LanguageVersions, v => v.Locale == "ko-KR");
    }

    [Fact]
    public async Task Item_without_a_thai_version_gets_no_thai_version()
    {
        await RunAsync();

        Assert.DoesNotContain(_cms.LanguageVersions, v => v.Key == KeyOf(_englishOnly));
    }

    [Fact]
    public async Task Only_localized_properties_go_into_the_thai_version()
    {
        _cms.Schemas["Text"] = new OptimizelyTypeSchema
        {
            Key = "Text",
            Properties = { ["text"] = new OptimizelyPropertySchema { Type = "string", IsLocalized = false } }
        };

        var r = await RunAsync();

        var thai = Assert.Single(_cms.LanguageVersions);
        Assert.Empty(thai.Properties);
        Assert.Contains(r.Items, i => i.SitecoreId == _thai.Id && i.Message!.Contains("not localized in the CMS"));
    }

    [Fact]
    public async Task Dry_run_plans_the_thai_version_and_writes_nothing()
    {
        var r = await RunAsync(dryRun: true);

        Assert.Empty(_cms.Created);
        Assert.Empty(_cms.LanguageVersions);
        Assert.Contains(r.Items, i => i.SitecoreId == _thai.Id && i.Status == MigrationItemStatus.DryRun && i.Message!.Contains("th-TH version"));
    }

    [Theory]
    [InlineData("th-TH", "th-TH")]
    [InlineData("ko-KR", "ko-KR")]
    [InlineData("zh-HK", "zh-Hant-HK")]
    [InlineData("zh-TW", "zh-Hant-TW")]
    [InlineData("zh-CN", null)]
    [InlineData("zh", null)]
    [InlineData("de-DE", null)]
    public void Sitecore_language_goes_to_the_enabled_cms_locale_with_the_same_language_and_country(string sitecore, string? cms) =>
        Assert.Equal(cms, MigrationEngine.CmsLocaleFor(sitecore, ["en", "th-TH", "zh-Hant-HK", "zh-Hant-TW", "ko-KR", "vi-VN"]));

    [Fact]
    public async Task Chinese_hong_kong_is_read_as_zh_HK_and_saved_as_zh_Hant_HK()
    {
        _sitecore.AddLanguages("zh-HK");
        _sitecore.Versions[(_thai.Id, "zh-HK")] = new() { ["Text"] = "<p>你好</p>" };
        _cms.EnabledLocales.Add("zh-Hant-HK");

        await RunAsync();

        Assert.Contains(_cms.LanguageVersions, v => v.Locale == "zh-Hant-HK" && v.Key == KeyOf(_thai));
        Assert.Contains(_cms.LanguageVersions, v => v.Locale == "th-TH" && v.Key == KeyOf(_thai));
    }

    [Fact]
    public async Task Without_all_languages_only_english_is_migrated()
    {
        await RunAsync(allLanguages: false);

        Assert.Empty(_cms.LanguageVersions);
        Assert.Equal(2, _cms.Created.Count);
    }

    private static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value,
        new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    [Fact]
    public async Task Thai_main_language_creates_the_items_in_thai_and_adds_english_as_a_version()
    {
        _cms.EnabledLocales.Clear();
        _cms.EnabledLocales.AddRange(["en", "th-TH"]);

        var r = await RunAsync(main: "th-TH");

        Assert.Equal(2, _cms.Created.Count);
        Assert.All(_cms.Created, c => Assert.Equal("th-TH", c.Locale)); // Thai is the master language
        var thai = _cms.Created.Single(c => KeyOf(_thai) == $"cms{_cms.Created.IndexOf(c) + 1}");
        Assert.Contains("สวัสดี", Json(thai.Properties["text"]));
        Assert.Contains(_cms.LanguageVersions, v => v.Key == KeyOf(_thai) && v.Locale == "en");
        Assert.Contains(_cms.LanguageVersions, v => v.Key == KeyOf(_englishOnly) && v.Locale == "en");
        Assert.DoesNotContain(_cms.LanguageVersions, v => v.Locale == "th-TH");
        Assert.Empty(r.Items.Where(i => i.Status == MigrationItemStatus.Failed));
        Assert.Equal("th-TH", _sitecore.Language);
    }

    [Fact]
    public async Task Item_without_a_thai_version_is_created_in_thai_with_the_english_content()
    {
        var r = await RunAsync(main: "th-TH");

        var note = _cms.Created.Single(c => KeyOf(_englishOnly) == $"cms{_cms.Created.IndexOf(c) + 1}");
        Assert.Equal("th-TH", note.Locale);
        Assert.Contains("Only English", Json(note.Properties["text"]));
        Assert.Contains(r.Items, i => i.SitecoreId == _englishOnly.Id && i.Status == MigrationItemStatus.Created
                                      && i.Message!.Contains("filled from en"));
        Assert.DoesNotContain(r.Items, i => i.SitecoreId == _thai.Id && i.Message!.Contains("filled from en"));
    }

    [Fact]
    public async Task English_main_language_fills_nothing_from_a_fallback()
    {
        var r = await RunAsync();

        Assert.DoesNotContain(r.Items, i => i.Message?.Contains("filled from") == true);
    }

    [Fact]
    public async Task Items_already_in_the_cms_get_their_thai_version_only_with_overwrite()
    {
        await RunAsync(allLanguages: false);

        await RunAsync();
        Assert.Empty(_cms.LanguageVersions);

        await RunAsync(overwrite: true);
        Assert.Single(_cms.LanguageVersions);
    }

    [Fact]
    public async Task Skipped_language_is_left_out()
    {
        var r = await RunAsync(skip: "th-TH");

        Assert.Equal(2, _cms.Created.Count);
        Assert.Empty(_cms.LanguageVersions);
        Assert.DoesNotContain(r.Items, i => i.Message?.StartsWith("[th-TH]") == true);
    }

    [Fact]
    public async Task Skipped_main_language_only_adds_the_other_languages_to_the_items_in_the_cms()
    {
        await RunAsync(allLanguages: false);
        var created = _cms.Created.Count;

        var r = await RunAsync(overwrite: true, skip: "en");

        Assert.Equal(created, _cms.Created.Count); // en is not migrated again
        Assert.Empty(_cms.Updated); // nor updated in en
        var thai = Assert.Single(_cms.LanguageVersions);
        Assert.Equal((KeyOf(_thai), "th-TH"), (thai.Key, thai.Locale));
        Assert.All(r.Items, i => Assert.True(i.Message?.StartsWith("[th-TH]") == true || i.Status == MigrationItemStatus.Skipped, i.Message));
    }

    [Fact]
    public async Task Skipped_main_language_without_overwrite_leaves_the_items_as_they_are()
    {
        await RunAsync(allLanguages: false);

        var r = await RunAsync(skip: "en");

        Assert.Empty(_cms.LanguageVersions);
        Assert.DoesNotContain(r.Items, i => i.Status is MigrationItemStatus.Updated or MigrationItemStatus.Created);
    }

    [Fact]
    public async Task Skipping_every_language_migrates_nothing()
    {
        var r = await RunAsync(skip: "en, th-TH");

        Assert.Empty(_cms.Created);
        Assert.Empty(r.Items);
        Assert.True(r.Success);
    }
}
