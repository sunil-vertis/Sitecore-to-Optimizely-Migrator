using System.Text.RegularExpressions;
using Migrator.Core.Abstractions;
using Migrator.Core.IdMap;
using Migrator.Core.Mapping;
using Migrator.Core.Models;
using Migrator.Core.Transforms;
using Serilog;

namespace Migrator.Core.Migration;

public sealed class MigrationEngine
{
    private readonly ISitecoreClient _sitecore;
    private readonly IOptimizelyClient _optimizely;
    private readonly IDamClient? _dam;
    private readonly ILogger _log;

    // DAM field IDs resolved once per run from the configured field names.
    private string? _damPathFieldId;
    private string? _damGuidFieldId;
    private DamFolderResolver? _damFolders;

    // Per run: full items (with standard fields such as __Final Renderings), media ids by path,
    // and datasource items that are placed inline on a page (path → page path).
    private readonly Dictionary<Guid, SitecoreItemDto> _fullItems = new();
    private readonly Dictionary<string, Guid?> _mediaIdsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _inlineDatasources = new(StringComparer.OrdinalIgnoreCase);

    // Per run: Sitecore ids and paths left out of the migration, including descendants.
    private readonly HashSet<Guid> _skipIds = [];
    private readonly List<string> _skipPaths = [];

    public MigrationEngine(
        ISitecoreClient sitecore,
        IOptimizelyClient optimizely,
        ILogger? logger = null,
        IDamClient? dam = null)
    {
        _sitecore = sitecore;
        _optimizely = optimizely;
        _dam = dam;
        _log = logger ?? Log.ForContext<MigrationEngine>();
    }

    public event EventHandler<MigrationProgressEventArgs>? Progress;

    // Per run with 'All languages': the language pass being run (null = the main language, which creates the items),
    // the items loaded by the main pass, and the Sitecore items the main pass saved or planned.
    private string? _languageLocale;
    private string _mainLocale = "en";
    private IReadOnlyList<SitecoreItemDto>? _loadedItems;
    private readonly HashSet<Guid> _mainHandled = [];
    private readonly HashSet<Guid> _mainCreated = [];
    private int _noLanguageVersion;

    public async Task<MigrationRunResult> RunAsync(
        MigrationOptions options,
        CancellationToken cancellationToken = default)
    {
        _languageLocale = null;
        _loadedItems = null;
        _mainHandled.Clear();
        _mainCreated.Clear();
        if (!options.AllLanguages)
            return await RunLanguageAsync(options, null, cancellationToken);

        var sitecoreMain = options.Sitecore.Language;
        var optiMain = options.Optimizely.Locale;
        _mainLocale = optiMain;
        var others = await OtherLanguagesAsync(options, cancellationToken);
        bool Skipped(string sitecore, string cms) =>
            options.SkipLanguages.Contains(sitecore) || options.SkipLanguages.Contains(cms);
        var skippedOthers = others.Where(o => Skipped(o.Sitecore, o.Cms)).Select(o => o.Cms).ToList();
        others = others.Where(o => !Skipped(o.Sitecore, o.Cms)).ToList();
        if (skippedOthers.Count > 0)
            Report($"Skip languages: {string.Join(", ", skippedOthers)} left out of this run.");

        _sitecore.UseLanguage(sitecoreMain);
        if (Skipped(sitecoreMain, optiMain))
        {
            if (others.Count == 0)
            {
                Report($"Skip languages: {optiMain} and every other language are skipped, so there is nothing to migrate.");
                return new MigrationRunResult { DryRun = options.DryRun, StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow, Success = true };
            }

            Report($"Language {optiMain} skipped (Skip languages): the items are loaded but not migrated; "
                   + $"{string.Join(", ", others.Select(o => o.Cms))} are added to the items already in the CMS."
                   + (options.OverwriteExisting ? "" : " 'Overwrite existing items' is off, so items already in the CMS keep their other languages as they are: tick it to add them."));
            var loaded = await RunLanguageAsync(options, null, cancellationToken, loadOnly: true);
            if (loaded.ValidationErrors.Count > 0 || _loadedItems is null)
                return loaded;
            return await RunOtherLanguagesAsync(options, others, loaded, sitecoreMain, optiMain, cancellationToken);
        }

        Report($"Language {optiMain} (main language: creates the items, so {optiMain} is their master language)...");
        _filledFromFallback.Clear();
        var useFallback = !string.Equals(sitecoreMain, FallbackLanguage, StringComparison.OrdinalIgnoreCase);
        _fallbackLanguage = useFallback ? FallbackLanguage : null;
        _fallbackMain = sitecoreMain;
        MigrationRunResult total;
        try
        {
            total = await RunLanguageAsync(options, null, cancellationToken);
        }
        finally
        {
            _fallbackLanguage = null;
            _sitecore.UseLanguage(sitecoreMain);
            _fullItems.Clear();
        }
        if (_filledFromFallback.Count > 0)
        {
            foreach (var row in total.Items.Where(r => _filledFromFallback.Contains(r.SitecoreId)
                         && r.Status is MigrationItemStatus.Created or MigrationItemStatus.Updated or MigrationItemStatus.DryRun))
                row.Message = $"{row.Message} (No {sitecoreMain} version in Sitecore: the {optiMain} master version was filled from {FallbackLanguage}.)";
            Report($"Language {optiMain}: {_filledFromFallback.Count} item(s) have no {sitecoreMain} version in Sitecore; "
                   + $"they were created in {optiMain} (master) with the {FallbackLanguage} content.");
        }
        if (total.ValidationErrors.Count > 0 || _loadedItems is null || others.Count == 0)
            return total;

        foreach (var row in total.Items)
            if (row.Status is MigrationItemStatus.DryRun or MigrationItemStatus.Created or MigrationItemStatus.Updated
                || !string.IsNullOrEmpty(row.OptimizelyKey))
                _mainHandled.Add(row.SitecoreId);
        foreach (var row in total.Items.Where(r => r.Status == MigrationItemStatus.Created))
            _mainCreated.Add(row.SitecoreId);

        return await RunOtherLanguagesAsync(options, others, total, sitecoreMain, optiMain, cancellationToken);
    }

    /// <summary>Adds each other language's versions to the items loaded by the main language, then totals the run.</summary>
    private async Task<MigrationRunResult> RunOtherLanguagesAsync(
        MigrationOptions options,
        IReadOnlyList<(string Sitecore, string Cms)> others,
        MigrationRunResult total,
        string sitecoreMain,
        string optiMain,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (var (sitecoreLanguage, locale) in others)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _languageLocale = locale;
                _noLanguageVersion = 0;
                options.Sitecore.Language = sitecoreLanguage;
                options.Optimizely.Locale = locale;
                _sitecore.UseLanguage(sitecoreLanguage);
                _fullItems.Clear();
                Report($"Language {locale}: adding the {locale} versions to the items"
                       + (string.Equals(sitecoreLanguage, locale, StringComparison.OrdinalIgnoreCase) ? "..." : $" (Sitecore {sitecoreLanguage})..."));

                var pass = await RunLanguageAsync(options, _loadedItems, cancellationToken);
                foreach (var row in pass.Items.Where(KeepLanguageRow))
                    total.Items.Add(row);
                total.Warnings.AddRange(pass.Warnings);
                total.ValidationErrors.AddRange(pass.ValidationErrors);
                var note = $"Language {locale}: {pass.Items.Count(r => KeepLanguageRow(r) && r.Status is MigrationItemStatus.Updated or MigrationItemStatus.DryRun)} item(s) with a {locale} version"
                           + (_noLanguageVersion > 0 ? $"; {_noLanguageVersion} item(s) have no {locale} version in Sitecore and keep only their other languages." : ".");
                Report(note);
            }
        }
        finally
        {
            _languageLocale = null;
            options.Sitecore.Language = sitecoreMain;
            options.Optimizely.Locale = optiMain;
            _sitecore.UseLanguage(sitecoreMain);
            _fullItems.Clear();
        }

        total.Success = total.Failed == 0 && total.ValidationErrors.Count == 0;
        total.FinishedAt = DateTimeOffset.UtcNow;
        Report($"Finished all languages. Created={total.Created}, Updated={total.Updated}, Skipped={total.Skipped}, Failed={total.Failed}, DryRun={total.DryRunCount}");
        return total;
    }

    /// <summary>
    /// The languages, besides the run's own, to migrate with 'All languages': each Sitecore language
    /// (/sitecore/system/Languages) with the CMS locale it is saved in. A Sitecore language goes to the enabled CMS
    /// locale with the same code (th-TH → th-TH), or else with the same language and country, whatever the script
    /// (zh-HK → zh-Hant-HK, zh-TW → zh-Hant-TW). Sitecore languages with no enabled CMS locale are left out.
    /// </summary>
    private async Task<IReadOnlyList<(string Sitecore, string Cms)>> OtherLanguagesAsync(MigrationOptions options, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> cms;
        try { cms = await _optimizely.GetEnabledLocalesAsync(cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { cms = []; Report($"Could not read the CMS languages: {ex.Message}"); }

        var sitecore = new List<string>();
        var root = await _sitecore.GetItemByPathAsync(SitecoreLanguagesPath, cancellationToken);
        if (root is not null)
            sitecore.AddRange((await _sitecore.GetChildrenAsync(root.Id, cancellationToken)).Select(l => l.Name));

        var main = new[] { options.Optimizely.Locale, options.Sitecore.Language };
        bool IsMain(string code) => main.Contains(code, StringComparer.OrdinalIgnoreCase);
        var pairs = new List<(string Sitecore, string Cms)>();
        var notInCms = new List<string>();
        foreach (var language in sitecore.Where(l => !IsMain(l)))
        {
            var locale = CmsLocaleFor(language, cms);
            if (locale is null)
                notInCms.Add(language);
            else if (!IsMain(locale) && !pairs.Any(p => string.Equals(p.Cms, locale, StringComparison.OrdinalIgnoreCase)))
                pairs.Add((language, locale));
        }

        Report($"All languages: Sitecore has {(sitecore.Count == 0 ? "(none found)" : string.Join(", ", sitecore))}; "
               + $"the CMS has {(cms.Count == 0 ? "(none found)" : string.Join(", ", cms))} enabled.");
        Report(pairs.Count == 0
            ? $"All languages: no other language is both in Sitecore and enabled in the CMS; only {options.Optimizely.Locale} is migrated."
            : $"All languages: {options.Optimizely.Locale} first, then "
              + string.Join(", ", pairs.Select(p => string.Equals(p.Sitecore, p.Cms, StringComparison.OrdinalIgnoreCase) ? p.Cms : $"{p.Cms} (Sitecore {p.Sitecore})")) + "."
              + (notInCms.Count == 0 ? "" : $" No enabled CMS language for {string.Join(", ", notInCms)}, so left out."));
        return pairs;
    }

    /// <summary>The enabled CMS locale for a Sitecore language code: the same code, or the same language and country.</summary>
    public static string? CmsLocaleFor(string sitecoreLanguage, IReadOnlyList<string> cmsLocales)
    {
        var exact = cmsLocales.FirstOrDefault(c => string.Equals(c, sitecoreLanguage, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;
        var (language, country) = LanguageAndCountry(sitecoreLanguage);
        if (country is null)
            return null; // "zh" alone could be any Chinese: no guess
        var matches = cmsLocales.Where(c => LanguageAndCountry(c) is var lc
            && string.Equals(lc.Language, language, StringComparison.OrdinalIgnoreCase)
            && string.Equals(lc.Country, country, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>"zh-Hant-HK" → (zh, HK); "th-TH" → (th, TH); "zh" → (zh, null). The script (Hant) is ignored.</summary>
    private static (string Language, string? Country) LanguageAndCountry(string code)
    {
        var parts = code.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        var country = parts.Skip(1).LastOrDefault(p => p.Length == 2 || (p.Length == 3 && p.All(char.IsDigit)));
        return (parts.Length > 0 ? parts[0] : code, country);
    }

    private const string SitecoreLanguagesPath = "/sitecore/system/Languages";

    /// <summary>Rows of a language pass that go into the report: its own rows (tagged [locale]) and failures.</summary>
    private bool KeepLanguageRow(MigrationItemResult row)
    {
        if (_languageLocale is null)
            return true;
        if (row.Message?.StartsWith(LanguageTag, StringComparison.Ordinal) == true)
            return true;
        if (row.Status != MigrationItemStatus.Failed)
            return false;
        row.Message = $"{LanguageTag} {row.Message}";
        return true;
    }

    private string LanguageTag => $"[{_languageLocale}]";

    /// <summary>True when the item has a version in the language it was read in (a missing version has no revision).</summary>
    internal static bool HasLanguageVersion(SitecoreItemDto item)
    {
        var revision = item.Fields.TryGetValue("__Revision", out var r) ? r.Value : null;
        var created = item.Fields.TryGetValue("__Created", out var c) ? c.Value : null;
        if (revision is null && created is null)
            return true; // standard fields not read: cannot tell, so assume it has one
        return !string.IsNullOrWhiteSpace(revision) || !string.IsNullOrWhiteSpace(created);
    }

    private async Task<MigrationRunResult> RunLanguageAsync(
        MigrationOptions options,
        IReadOnlyList<SitecoreItemDto>? preloaded,
        CancellationToken cancellationToken,
        bool loadOnly = false)
    {
        _containerChildren.Clear();
        _damChecked.Clear();
        _childFolders.Clear();
        _undefinedByType.Clear();
        _schemas.Clear();
        _itemsById.Clear();
        _itemsByPath.Clear();
        _savedFingerprints.Clear();
        var result = new MigrationRunResult
        {
            DryRun = options.DryRun,
            StartedAt = DateTimeOffset.UtcNow
        };

        var validation = MappingValidator.Validate(options.Mapping);
        result.ValidationErrors.AddRange(validation.Errors);
        foreach (var warning in validation.Warnings)
            _log.Warning("Mapping warning: {Warning}", warning);

        if (!validation.IsValid)
        {
            result.Success = false;
            result.FinishedAt = DateTimeOffset.UtcNow;
            _log.Error("Mapping validation failed with {Count} error(s).", validation.Errors.Count);
            return result;
        }

        if (string.IsNullOrWhiteSpace(options.Paths.SitecoreSourcePath))
        {
            result.ValidationErrors.Add("Sitecore source path is required.");
            result.Success = false;
            result.FinishedAt = DateTimeOffset.UtcNow;
            return result;
        }

        if (options.UseDam)
        {
            var damError = await PrepareDamAsync(options, cancellationToken);
            if (damError is not null)
            {
                result.ValidationErrors.Add(damError);
                result.Success = false;
                result.FinishedAt = DateTimeOffset.UtcNow;
                return result;
            }
        }

        var index = new MappingIndex(options.Mapping);
        using var idMap = new IdMapStore(options.IdMapDatabasePath);

        IReadOnlyList<SitecoreItemDto> items;
        if (preloaded is not null)
            items = preloaded; // a language pass: the same items as the main pass (their fields are read again in the language)
        else if (options.Paths.SingleItemOnly)
        {
            Report($"Loading single Sitecore item '{options.Paths.SitecoreSourcePath}'...");
            var single = await _sitecore.GetItemByPathAsync(options.Paths.SitecoreSourcePath, cancellationToken);
            items = single is null ? [] : [single];
        }
        else if (options.Paths.FirstLevelChildrenOnly)
        {
            Report($"Loading first-level children of '{options.Paths.SitecoreSourcePath}'...");
            var parent = await _sitecore.GetItemByPathAsync(options.Paths.SitecoreSourcePath, cancellationToken);
            items = parent is null ? [] : await _sitecore.GetChildrenAsync(parent.Id, cancellationToken);
        }
        else
        {
            Report("Loading Sitecore subtree...");
            var loadProgress = new Progress<string>(msg => Report(msg));
            items = await _sitecore.GetSubtreeAsync(
                options.Paths.SitecoreSourcePath,
                cancellationToken,
                loadProgress);
        }

        if (items.Count == 0)
        {
            result.ValidationErrors.Add(
                options.Paths.SingleItemOnly
                    ? $"No item found at '{options.Paths.SitecoreSourcePath}'."
                    : options.Paths.FirstLevelChildrenOnly
                        ? $"No child items found under '{options.Paths.SitecoreSourcePath}' (or the item does not exist)."
                        : $"No items found under '{options.Paths.SitecoreSourcePath}'.");
            result.Success = false;
            result.FinishedAt = DateTimeOffset.UtcNow;
            return result;
        }

        if (preloaded is null)
        {
            items = await ExcludeSkippedItemsAsync(items, options.SkipItemIds, result, cancellationToken);
            if (items.Count == 0)
            {
                result.Success = result.Failed == 0;
                result.FinishedAt = DateTimeOffset.UtcNow;
                Report("Nothing left to migrate after the skip list.");
                return result;
            }

            if (options.MaxItems > 0 && items.Count > options.MaxItems)
                items = items.Take(options.MaxItems).ToList();
            _loadedItems = items;
        }

        _log.Information("Loaded {Count} Sitecore item(s) from {Path}", items.Count, options.Paths.SitecoreSourcePath);
        if (loadOnly)
        {
            // The main language is skipped: the items are only loaded, for the other languages.
            result.Success = true;
            result.FinishedAt = DateTimeOffset.UtcNow;
            return result;
        }

        // Parents before children: sort by path depth
        var ordered = items.OrderBy(i => i.Path.Count(c => c == '/')).ThenBy(i => i.Path).ToList();
        var byId = ordered.ToDictionary(i => i.Id);
        if (_languageLocale is null)
            await CheckMappingAgainstCmsAsync(ordered, index, result, cancellationToken);

        // Pass A: media (to the DAM when enabled, otherwise to CMS media)
        var mediaItems = ordered.Where(i => i.IsMediaItem || IsMediaMapped(index, i)).ToList();

        // The CMS container is only needed when something is written to CMS:
        // content items always, media only when it goes to CMS instead of the DAM.
        var needsContainer = ordered.Count > mediaItems.Count || (!options.UseDam && mediaItems.Count > 0);
        if (needsContainer && string.IsNullOrWhiteSpace(options.Paths.OptimizelyTargetContainerKey))
        {
            result.ValidationErrors.Add(
                "Optimizely target container key is required (the CMS folder/page where content is created).");
            result.Success = false;
            result.FinishedAt = DateTimeOffset.UtcNow;
            return result;
        }
        // A language pass only adds versions to the items the main pass made: media (shared by all languages),
        // the container mapping, folders and references were done by the main pass.
        if (_languageLocale is null)
            await MapSourceItemToContainerAsync(ordered, options, index, idMap, cancellationToken);

        if (_languageLocale is null)
            Report(options.UseDam
                ? $"Pass A — media to DAM ({mediaItems.Count} item(s))..."
                : $"Pass A — media ({mediaItems.Count} item(s))...");
        foreach (var media in _languageLocale is null ? mediaItems : [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsMediaFolder(media) && !IsMediaMapped(index, media))
            {
                // A media library folder has no file to download; its files go into the matching DAM folder.
                var folderResult = new MigrationItemResult
                {
                    SitecoreId = media.Id,
                    SitecorePath = media.Path,
                    TemplateName = media.TemplateName,
                    Status = MigrationItemStatus.Skipped,
                    Message = $"Skipped media folder {media.Path}: it has no file; its files are uploaded on their own rows."
                };
                result.Items.Add(folderResult);
                Report(folderResult.Message, result.Items.Count, ordered.Count, folderResult);
                continue;
            }
            var itemResult = options.UseDam
                ? await MigrateMediaToDamAsync(media, options, idMap, cancellationToken)
                : await MigrateMediaAsync(media, options, index, idMap, cancellationToken);
            result.Items.Add(itemResult);
            Report(itemResult.Message ?? itemResult.Status.ToString(), result.Items.Count, ordered.Count, itemResult);
            if (itemResult.Status == MigrationItemStatus.Failed && !options.ContinueOnError)
            {
                result.Success = false;
                result.FinishedAt = DateTimeOffset.UtcNow;
                return result;
            }
        }

        // Pass B: structure + fields (non-reference first is handled by transformers resolving missing keys as null)
        var contentItems = ordered.Where(i => !mediaItems.Contains(i)).ToList();
        _pageFolders.Clear();
        _pageFolderPaths.Clear();
        _pageFolderKeys.Clear();
        if (options.Paths.DataBlocksInPageFolders)
        {
            // Only the data-folder blocks are migrated, as shared blocks, so none of them is placed inline on a page.
            _inlineDatasources.Clear();
            await PreparePageFoldersAsync(contentItems, index, options, cancellationToken);
        }
        else if (_languageLocale is null)
        {
            await FindInlineDatasourcesAsync(contentItems, index, cancellationToken);
        }
        Report($"Pass B — content ({contentItems.Count} item(s))...");
        // When an item fails or is skipped without an Optimizely item, its children are skipped too
        // (they would otherwise land in the wrong place). The Sitecore path item itself is exempt, so an
        // unmapped container at the path still lets its children go into the target container.
        var notMigrated = new List<(string Path, MigrationItemStatus Status)>();
        var sourceRootPath = options.Paths.SitecoreSourcePath.TrimEnd('/');
        // Dry run: pages planned earlier in this run count as parents (a dry run does not write the ID map).
        var plannedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in contentItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blockedBy = notMigrated.FirstOrDefault(p => item.Path.StartsWith(p.Path + "/", StringComparison.OrdinalIgnoreCase));
            MigrationItemResult itemResult;
            var migratePage = options.Paths.DataBlocksInPageFolders && PageFolderOf(item) is null
                && IsPageForPageFolderMode(item, index, options, sourceRootPath);
            var pageParent = migratePage ? ParentPath(item.Path) : null;
            if (migratePage && pageParent is not null && string.IsNullOrEmpty(idMap.GetOptimizelyKeyByPath(pageParent))
                && !(options.DryRun && plannedPages.Contains(pageParent)))
            {
                itemResult = new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    OptimizelyContentType = index.Find(item)?.OptimizelyContentType,
                    Status = MigrationItemStatus.Skipped,
                    Message = $"Skipped {item.Path}: its parent page {pageParent} is not in the CMS, so the page has nowhere to go."
                };
            }
            else if (options.Paths.DataBlocksInPageFolders && PageFolderOf(item) is null && !migratePage)
            {
                // Pages, bucket folders and the data folders themselves only give the folder names.
                itemResult = new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    OptimizelyContentType = index.Find(item)?.OptimizelyContentType,
                    Status = MigrationItemStatus.Skipped,
                    Message = $"Skipped {item.Path}: with 'Data blocks into page folders' only the blocks in the pages' data folders are migrated."
                };
            }
            // Datasources used on a page keep their "Placed inline" result.
            else if (blockedBy.Path is not null && !_inlineDatasources.ContainsKey(item.Path))
            {
                itemResult = new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    OptimizelyContentType = index.Find(item)?.OptimizelyContentType,
                    Status = MigrationItemStatus.Skipped,
                    Message = $"Skipped: parent {blockedBy.Path} was {(blockedBy.Status == MigrationItemStatus.Failed ? "failed" : "skipped")}."
                };
            }
            else
            {
                itemResult = await MigrateContentAsync(item, byId, options, index, idMap, pass: 1, cancellationToken);
                var isRoot = string.Equals(item.Path.TrimEnd('/'), sourceRootPath, StringComparison.OrdinalIgnoreCase);
                // An unmapped data folder (Page Data, …) only groups a page's components: its children
                // still go under the page, as before.
                var isUnmappedDataFolder = index.Find(item) is null && IsDataFolder(item);
                // In page-folder mode the blocks do not sit under their page, so a page that is not migrated
                // does not hold them back.
                if (!isRoot && !isUnmappedDataFolder && !options.Paths.DataBlocksInPageFolders && _languageLocale is null
                    && itemResult.Status is MigrationItemStatus.Failed or MigrationItemStatus.Skipped
                    && string.IsNullOrEmpty(idMap.GetOptimizelyKey(item.Id)))
                {
                    notMigrated.Add((item.Path, itemResult.Status));
                }
            }

            if (migratePage && itemResult.Status == MigrationItemStatus.DryRun)
                plannedPages.Add(item.Path.TrimEnd('/'));
            result.Items.Add(itemResult);
            Report(itemResult.Message ?? itemResult.Status.ToString(), result.Items.Count, ordered.Count, itemResult);
            if (itemResult.Status == MigrationItemStatus.Failed && !options.ContinueOnError)
            {
                result.Success = false;
                result.FinishedAt = DateTimeOffset.UtcNow;
                return result;
            }
        }

        // Pass C: patch references / content areas now that ID map is populated.
        // Skipped when overwrite is off so existing items stay untouched.
        // With overwrite off, only items saved in this run are patched; existing items stay untouched.
        {
        Report(options.OverwriteExisting
            ? "Pass C — patching references..."
            : "Pass C — patching references of items saved in this run (overwrite existing items is off)...");
        foreach (var item in contentItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (options.DryRun || _languageLocale is not null)
                continue;

            // Pages are not touched with 'Data blocks into page folders'.
            if (options.Paths.DataBlocksInPageFolders && PageFolderOf(item) is null
                && !IsPageForPageFolderMode(item, index, options, sourceRootPath))
                continue;

            var existing = idMap.Get(item.Id);
            if (existing is null)
                continue;
            if (!options.OverwriteExisting && !_savedFingerprints.ContainsKey(existing.OptimizelyKey))
                continue; // existing item not saved in this run: leave it as it is

            // Children of failed or skipped items were not migrated in this run.
            if (notMigrated.Any(p => item.Path.StartsWith(p.Path + "/", StringComparison.OrdinalIgnoreCase)))
                continue;

            var typeMap = index.Find(item);
            if (typeMap is null)
                continue;

            // Folders (SysContentFolder) have no versions/locales — skip reference patch.
            if (string.Equals(typeMap.CreateAs, "folder", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var properties = await BuildPropertiesAsync(item, typeMap, index, idMap, options, cancellationToken);

                // Nothing new to patch (no reference was resolved after Pass B saved it): do not save again,
                // which would only add another version.
                if (_savedFingerprints.TryGetValue(existing.OptimizelyKey, out var saved) && saved == Fingerprint(properties))
                    continue;

                await SaveDroppingMissingReferencesAsync(
                    () => _optimizely.UpdateContentAsync(
                        existing.OptimizelyKey,
                        options.Optimizely.Locale,
                        item.DisplayName,
                        properties,
                        cancellationToken),
                    properties,
                    null,
                    item.Path,
                    cancellationToken);

                result.Items.Add(new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    OptimizelyContentType = typeMap.OptimizelyContentType,
                    OptimizelyKey = existing.OptimizelyKey,
                    Status = MigrationItemStatus.Updated,
                    Message = $"Patched references: {item.Path}"
                });
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to patch references for {Path}", item.Path);
                var failed = new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    OptimizelyContentType = typeMap.OptimizelyContentType,
                    OptimizelyKey = existing.OptimizelyKey,
                    Status = MigrationItemStatus.Failed,
                    Message = $"Patch failed: {ex.Message}"
                };
                result.Items.Add(failed);
                if (!options.ContinueOnError)
                {
                    result.Success = false;
                    result.FinishedAt = DateTimeOffset.UtcNow;
                    return result;
                }
            }
        }
        }

        // Pass D: publish. Every save above creates a draft version, so publish after the last save.
        if (options.PublishAfterSave && !options.DryRun)
        {
            var toPublish = result.Items
                .Where(i => i.Status is MigrationItemStatus.Created or MigrationItemStatus.Updated)
                .Where(i => !string.IsNullOrEmpty(i.OptimizelyKey) && !IsNotPublishable(i.OptimizelyContentType))
                .GroupBy(i => i.OptimizelyKey!, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToList();
            await PublishItemsAsync(toPublish.Select(i => (i.OptimizelyKey!, i.SitecoreId, i.SitecorePath, i.TemplateName, i.OptimizelyContentType)).ToList(),
                options, result, cancellationToken);
        }

        result.Success = result.Failed == 0;
        result.FinishedAt = DateTimeOffset.UtcNow;
        Report($"Finished. Created={result.Created}, Updated={result.Updated}, Skipped={result.Skipped}, Failed={result.Failed}, DryRun={result.DryRunCount}");
        return result;
    }

    /// <summary>Moves an existing CMS item under <paramref name="containerKey"/> when it is somewhere else.</summary>
    private async Task MoveUnderParentIfNeededAsync(
        SitecoreItemDto item, string existingKey, string containerKey, IdMapStore idMap, List<string> notes, CancellationToken cancellationToken,
        bool alwaysMove = false)
    {
        if (string.IsNullOrEmpty(containerKey) || string.Equals(existingKey, containerKey, StringComparison.OrdinalIgnoreCase))
            return;

        // Never move an existing page away from the CMS page of its Sitecore parent (for example "First level
        // children" with the Home key would take About Ricoh's sub-pages out of About Ricoh).
        // Child blocks of a list block always go to the folder named after that block.
        var slash = item.Path.TrimEnd('/').LastIndexOf('/');
        var parentKey = slash > 0 ? idMap.GetOptimizelyKeyByPath(item.Path[..slash]) : null;
        if (!alwaysMove && !string.IsNullOrEmpty(parentKey)
            && !string.Equals(parentKey, containerKey, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parentKey, existingKey, StringComparison.OrdinalIgnoreCase)
            && await _optimizely.ContentExistsAsync(parentKey, cancellationToken))
        {
            notes.Add($"Not moved to {containerKey}: its Sitecore parent is the CMS page {parentKey}, so it stays there.");
            return;
        }

        var currentContainer = await _optimizely.GetContainerAsync(existingKey, cancellationToken);
        if (string.IsNullOrEmpty(currentContainer) || string.Equals(currentContainer, containerKey, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            await _optimizely.MoveAsync(existingKey, containerKey, cancellationToken);
            notes.Add($"Moved from {currentContainer} to {containerKey}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Could not move {Path} to {Container}", item.Path, containerKey);
            notes.Add($"Could not move it under {containerKey}: {ex.Message}");
        }
    }

    /// <summary>Folders have no versions to publish, and DAM assets are not CMS content.</summary>
    /// <summary>A folder that only holds a page's components, such as "Page Data", "Data" or "... Folder".</summary>
    private static bool IsDataFolder(SitecoreItemDto item) =>
        Regex.IsMatch(item.TemplateName ?? "", @"(^|\s)(Data|Folder)$", RegexOptions.IgnoreCase)
        || string.Equals(item.Name, "Data", StringComparison.OrdinalIgnoreCase);

    private static bool IsNotPublishable(string? contentType) =>
        string.IsNullOrEmpty(contentType)
        || string.Equals(contentType, "SysContentFolder", StringComparison.OrdinalIgnoreCase)
        || contentType.StartsWith("DAM", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Publishes the latest version of each item. Items that are already published are left as they are.
    /// A failure is reported as a Failed row ("Publish failed") but does not undo the save.
    /// </summary>
    private async Task<int> PublishItemsAsync(
        IReadOnlyList<(string Key, Guid SitecoreId, string Path, string? TemplateName, string? ContentType)> items,
        MigrationOptions options,
        MigrationRunResult result,
        CancellationToken cancellationToken)
    {
        Report($"Pass D — publishing ({items.Count} item(s))...");
        var published = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await _optimizely.PublishAsync(item.Key, options.Optimizely.Locale, cancellationToken))
                {
                    published++;
                    Report($"Published {item.Path} → {item.Key}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Error(ex, "Publish failed for {Path}", item.Path);
                var failed = new MigrationItemResult
                {
                    SitecoreId = item.SitecoreId,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName ?? string.Empty,
                    OptimizelyContentType = item.ContentType,
                    OptimizelyKey = item.Key,
                    Status = MigrationItemStatus.Failed,
                    Message = $"Publish failed (saved as draft): {ex.Message}"
                };
                result.Items.Add(failed);
                Report(failed.Message, item: failed);
            }
        }

        Report($"Pass D — published {published} item(s).");
        return published;
    }

    /// <summary>
    /// Publishes items that were migrated earlier (from the id map) under the Sitecore source path,
    /// for example content that was migrated before publishing was added. Folders are skipped.
    /// </summary>
    public async Task<MigrationRunResult> PublishMigratedAsync(MigrationOptions options, CancellationToken cancellationToken = default)
    {
        var result = new MigrationRunResult { DryRun = options.DryRun, StartedAt = DateTimeOffset.UtcNow };
        using var idMap = new IdMapStore(options.IdMapDatabasePath);
        var entries = idMap.ListUnderPath(options.Paths.SitecoreSourcePath)
            .Where(e => !IsNotPublishable(e.ContentType))
            .ToList();

        if (options.DryRun)
        {
            Report($"Dry-run: {entries.Count} migrated item(s) under {options.Paths.SitecoreSourcePath} would be published.");
        }
        else
        {
            var published = await PublishItemsAsync(
                entries.Select(e => (e.OptimizelyKey, e.SitecoreItemId, e.SourcePath, (string?)null, (string?)e.ContentType)).ToList(),
                options, result, cancellationToken);
            Report($"Published {published} of {entries.Count} migrated item(s); the others were already published.");
        }

        result.Success = result.Failed == 0;
        result.FinishedAt = DateTimeOffset.UtcNow;
        return result;
    }

    /// <summary>A Sitecore media library folder ("Media folder", "Node" or a "... Folder" template), which has no file.</summary>
    public static bool IsMediaFolder(SitecoreItemDto item) =>
        Regex.IsMatch(item.TemplateName ?? "", @"^(Media folder|Node|Folder)$|\bFolder$", RegexOptions.IgnoreCase);

    private static bool IsMediaMapped(MappingIndex index, SitecoreItemDto item)
    {
        var map = index.Find(item);
        return map is not null &&
               string.Equals(map.CreateAs, "media", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<MigrationItemResult> MigrateMediaAsync(
        SitecoreItemDto item,
        MigrationOptions options,
        MappingIndex index,
        IdMapStore idMap,
        CancellationToken cancellationToken)
    {
        var typeMap = index.Find(item);
        if (typeMap is null)
        {
            if (options.Mapping.Defaults.SkipUnmappedTemplates)
            {
                return new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    Status = MigrationItemStatus.Skipped,
                    Message = $"Skipped unmapped media template '{item.TemplateName}'"
                };
            }

            return Fail(item, null, $"No mapping for media template '{item.TemplateName}' ({item.TemplateId})");
        }

        var existingKey = idMap.GetOptimizelyKey(item.Id);
        if (!string.IsNullOrEmpty(existingKey) && !options.OverwriteExisting)
        {
            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                OptimizelyKey = existingKey,
                Status = MigrationItemStatus.Skipped,
                Message = $"Skipped existing media: {item.Path}"
            };
        }

        if (options.DryRun)
        {
            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                OptimizelyKey = existingKey,
                Status = MigrationItemStatus.DryRun,
                Message = $"Dry-run media: {item.Path} → {typeMap.OptimizelyContentType}"
            };
        }

        try
        {
            var binary = await _sitecore.DownloadMediaAsync(item.Id, cancellationToken);
            if (binary is null)
                return Fail(item, typeMap.OptimizelyContentType, "Media binary download returned null.");

            var upload = await _optimizely.UploadMediaAsync(
                binary.FileName,
                binary.ContentType,
                binary.Data,
                options.Paths.OptimizelyTargetContainerKey,
                cancellationToken);

            idMap.Upsert(new IdMapEntry
            {
                SitecoreItemId = item.Id,
                OptimizelyKey = upload.Key,
                ContentType = typeMap.OptimizelyContentType,
                SourcePath = item.Path,
                TargetPath = options.Paths.OptimizelyTargetPathLabel,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                OptimizelyKey = upload.Key,
                Status = string.IsNullOrEmpty(existingKey) ? MigrationItemStatus.Created : MigrationItemStatus.Updated,
                Message = $"Uploaded media: {item.Name}"
            };
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Media migration failed for {Path}", item.Path);
            return Fail(item, typeMap.OptimizelyContentType, ex.Message);
        }
    }

    /// <summary>
    /// Checks the DAM client and finds the IDs of the Sitecore Path / Sitecore GUID fields.
    /// Returns an error message, or null when the DAM is ready.
    /// </summary>
    private async Task<string?> PrepareDamAsync(MigrationOptions options, CancellationToken cancellationToken)
    {
        if (_dam is null || options.Dam is null)
            return "DAM is enabled but no DAM client/settings were provided.";

        var pathName = options.Dam.SitecorePathFieldName.Trim();
        var guidName = options.Dam.SitecoreGuidFieldName.Trim();
        if (string.IsNullOrEmpty(pathName) || string.IsNullOrEmpty(guidName))
            return "DAM field names for Sitecore Path and Sitecore GUID are required.";

        Report($"Checking DAM fields '{pathName}' and '{guidName}'...");
        IReadOnlyDictionary<string, string> ids;
        try
        {
            ids = await _dam.ResolveFieldIdsAsync([pathName, guidName], cancellationToken);
        }
        catch (Exception ex)
        {
            return $"Could not read DAM fields: {ex.Message}";
        }

        var missing = new[] { pathName, guidName }.Where(n => !ids.ContainsKey(n)).ToList();
        if (missing.Count > 0)
        {
            return $"DAM text field(s) not found: {string.Join(", ", missing.Select(m => $"'{m}'"))}. " +
                   "Create them in CMP Settings > Fields (type Text) or fix the names.";
        }

        _damPathFieldId = ids[pathName];
        _damGuidFieldId = ids[guidName];
        _damFolders = options.Dam.MirrorSitecoreFolders ? new DamFolderResolver(_dam, options.Dam.FolderId) : null;
        return null;
    }

    private async Task<MigrationItemResult> MigrateMediaToDamAsync(
        SitecoreItemDto item,
        MigrationOptions options,
        IdMapStore idMap,
        CancellationToken cancellationToken)
    {
        var folderText = DamFolderText(item.Path, options);
        if (options.DryRun)
        {
            var known = idMap.GetDamAsset(item.Id);
            string message;
            try
            {
                if (known is not null)
                {
                    message = $"Dry-run: already in DAM as {known.AssetId}; would make sure it is in {folderText}";
                }
                else
                {
                    // Read-only lookup, so the dry run shows what would be reused instead of uploaded.
                    var found = await FindInDamByGuidAsync(item.Id, cancellationToken);
                    message = found.Count > 0
                        ? $"Dry-run: already in DAM as {string.Join(", ", found.Select(a => a.Id))} (found by Sitecore GUID); would reuse it, not upload, and make sure it is in {folderText}"
                        : $"Dry-run DAM upload: {item.Path} → {folderText} (Sitecore Path + GUID fields)";
                    known = found.Count > 0 ? new DamAssetEntry { AssetId = found[0].Id } : null;
                }
            }
            catch (Exception ex)
            {
                message = $"Dry-run: could not check the DAM for this item: {ex.Message}";
            }

            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = "DAM",
                OptimizelyKey = known?.AssetId,
                Status = MigrationItemStatus.DryRun,
                Message = message
            };
        }

        try
        {
            var outcome = await EnsureDamAssetAsync(item.Id, item.Path, item.DisplayName, options, idMap, cancellationToken);
            if (outcome is null)
                return Fail(item, "DAM", "Media binary download returned null.");

            var asset = outcome.Entry;
            var changes = new List<string>();
            if (outcome.Linked) changes.Add("found in DAM by Sitecore GUID (reused, not uploaded)");
            if (outcome.Moved) changes.Add($"moved to {folderText}");
            if (outcome.FieldsWritten && !outcome.Uploaded) changes.Add("Sitecore Path/GUID fields updated");
            if (outcome.Note is not null) changes.Add(outcome.Note);

            var status = outcome.Uploaded ? MigrationItemStatus.Created
                : outcome.Linked || outcome.Moved || outcome.FieldsWritten ? MigrationItemStatus.Updated
                : MigrationItemStatus.Skipped;

            var message = status switch
            {
                MigrationItemStatus.Created => $"Uploaded to DAM: {item.Name} → {asset.AssetId} in {folderText}",
                MigrationItemStatus.Updated => $"DAM asset {asset.AssetId}: {string.Join("; ", changes)}",
                _ => $"Skipped existing DAM asset: {item.Path} → {asset.AssetId} (already in {folderText})"
            };
            if (outcome.Uploaded && outcome.Note is not null)
                message += $"; {outcome.Note}";

            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = $"DAM:{asset.AssetType}",
                OptimizelyKey = asset.AssetId,
                Status = status,
                Message = message
            };
        }
        catch (Exception ex)
        {
            _log.Error(ex, "DAM migration failed for {Path}", item.Path);
            return Fail(item, "DAM", ex.Message);
        }
    }

    private sealed record DamEnsureOutcome(
        DamAssetEntry Entry,
        bool Uploaded,
        bool Linked,
        bool Moved,
        bool FieldsWritten,
        string? Note);

    private static string DamFolderText(string sitecorePath, MigrationOptions options)
    {
        if (options.Dam?.MirrorSitecoreFolders != true)
            return string.IsNullOrWhiteSpace(options.Dam?.FolderId) ? "the DAM library root" : "the DAM folder";

        var relative = DamFolderResolver.DisplayPathFor(sitecorePath);
        var root = string.IsNullOrWhiteSpace(options.Dam?.FolderId) ? "" : "DAM folder";
        return relative.Length == 0
            ? (root.Length == 0 ? "the DAM library root" : root)
            : $"{root}/{relative}";
    }

    /// <summary>The DAM folder the item belongs in (mirrored Sitecore folder, or the configured folder).</summary>
    private async Task<string?> ResolveDamFolderAsync(string sitecorePath, MigrationOptions options, CancellationToken cancellationToken)
    {
        if (_damFolders is not null)
            return await _damFolders.EnsureFolderForItemAsync(sitecorePath, cancellationToken);

        return string.IsNullOrWhiteSpace(options.Dam?.FolderId) ? null : options.Dam!.FolderId.Trim();
    }

    /// <summary>
    /// DAM assets whose Sitecore GUID field holds this item's id. Each hit is re-checked against
    /// the asset's own field value, so only exact matches count. Non-archived and oldest first.
    /// </summary>
    private async Task<IReadOnlyList<DamAssetResult>> FindInDamByGuidAsync(Guid mediaId, CancellationToken cancellationToken)
    {
        var hits = new Dictionary<string, DamAssetResult>(StringComparer.Ordinal);
        foreach (var value in new[] { mediaId.ToString("B").ToUpperInvariant(), mediaId.ToString("D") })
        {
            foreach (var asset in await _dam!.FindAssetsByFieldAsync(_damGuidFieldId!, value, cancellationToken))
                hits.TryAdd(asset.Id, asset);

            if (hits.Count > 0)
                break;
        }

        var confirmed = new List<DamAssetResult>();
        foreach (var asset in hits.Values)
        {
            var fields = await _dam!.GetFieldValuesAsync(asset.Id, cancellationToken);
            if (fields.TryGetValue(_damGuidFieldId!, out var stored) && Guid.TryParse(stored?.Trim(), out var g) && g == mediaId)
                confirmed.Add(asset);
        }

        return confirmed
            .OrderBy(a => a.IsArchived)
            .ThenBy(a => a.CreatedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Makes sure a Sitecore media item exists exactly once in the DAM, in its folder, with its
    /// Sitecore Path and GUID fields set. Order: local ID map, then a DAM search by Sitecore GUID
    /// (assets uploaded by an earlier run, another machine or a teammate), and only then an upload.
    /// Returns null when Sitecore returned no binary.
    /// </summary>
    private async Task<DamEnsureOutcome?> EnsureDamAssetAsync(
        Guid mediaId,
        string sitecorePath,
        string? title,
        MigrationOptions options,
        IdMapStore idMap,
        CancellationToken cancellationToken,
        bool retryIfStale = true)
    {
        var targetFolder = await ResolveDamFolderAsync(sitecorePath, options, cancellationToken);
        var entry = idMap.GetDamAsset(mediaId);
        bool uploaded = false, linked = false, moved = false, fieldsWritten = false;
        string? note = null;
        IReadOnlyDictionary<string, string?>? currentFields = null;

        // The ID map can be out of date: the asset may have been deleted or moved in the DAM.
        // Check the DAM before trusting it.
        if (entry is not null)
        {
            var live = await _dam!.GetAssetAsync(entry.AssetId, entry.AssetType, cancellationToken);
            if (live is null)
            {
                _log.Warning("DAM asset {AssetId} for {Path} no longer exists; uploading it again", entry.AssetId, sitecorePath);
                note = $"previous DAM asset {entry.AssetId} no longer existed";
                idMap.RemoveDamAsset(mediaId);
                entry = null;
            }
            else if (!string.Equals(live.FolderId, entry.FolderId, StringComparison.Ordinal))
            {
                entry = new DamAssetEntry
                {
                    SitecoreItemId = entry.SitecoreItemId,
                    AssetId = entry.AssetId,
                    AssetType = entry.AssetType,
                    Url = entry.Url ?? live.Url,
                    SitecorePath = entry.SitecorePath,
                    FieldsSet = entry.FieldsSet,
                    FolderId = live.FolderId,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                idMap.UpsertDamAsset(entry);
            }
        }

        var fromIdMap = entry is not null;
        if (entry is null)
        {
            var found = await FindInDamByGuidAsync(mediaId, cancellationToken);
            if (found.Count > 0)
            {
                var pick = found.FirstOrDefault(a => !a.IsArchived && a.FolderId == targetFolder) ?? found[0];
                if (found.Count > 1)
                {
                    note = $"DAM already had {found.Count} assets with this Sitecore GUID ({string.Join(", ", found.Select(a => a.Id))}); using {pick.Id}, delete the others in the DAM";
                    _log.Warning("Duplicate DAM assets for {Path}: {Ids}", sitecorePath, found.Select(a => a.Id));
                }
                else if (pick.IsArchived)
                {
                    note = $"the DAM asset {pick.Id} is archived";
                }

                entry = RecordDamAsset(idMap, mediaId, pick.Id, pick.Type, pick.Url, sitecorePath, fieldsSet: false, pick.FolderId);
                currentFields = await _dam!.GetFieldValuesAsync(pick.Id, cancellationToken);
                linked = true;
            }
            else
            {
                var binary = await _sitecore.DownloadMediaAsync(mediaId, cancellationToken);
                if (binary is null)
                    return null;

                var upload = await _dam!.UploadAssetAsync(
                    binary.FileName,
                    binary.ContentType,
                    binary.Data,
                    string.IsNullOrWhiteSpace(title) ? binary.FileName : title,
                    targetFolder,
                    cancellationToken);

                // Save the mapping before anything else, so a later failure never causes a second upload.
                entry = RecordDamAsset(idMap, mediaId, upload.Id, upload.Type, upload.Url, sitecorePath, fieldsSet: false, targetFolder);
                uploaded = true;
            }
        }

        try
        {
            // 1. Folder: move it when it is not where the Sitecore folder says it belongs.
            if (targetFolder is not null && !string.Equals(entry.FolderId, targetFolder, StringComparison.Ordinal))
            {
                await _dam!.MoveAssetAsync(entry.AssetId, entry.AssetType, targetFolder, cancellationToken);
                entry = WithChanges(entry, folderId: targetFolder);
                idMap.UpsertDamAsset(entry);
                moved = true;
            }

            // 2. Fields: write when not written yet, when overwriting, or when they differ from Sitecore.
            var guidText = mediaId.ToString("B").ToUpperInvariant();
            var needFields = !entry.FieldsSet || options.OverwriteExisting ||
                             !string.Equals(entry.SitecorePath, sitecorePath, StringComparison.Ordinal);
            if (needFields && currentFields is not null &&
                currentFields.TryGetValue(_damPathFieldId!, out var path) && path == sitecorePath &&
                currentFields.TryGetValue(_damGuidFieldId!, out var guid) && guid == guidText &&
                !options.OverwriteExisting)
            {
                needFields = false; // Found asset already carries the right values.
            }

            if (needFields)
            {
                try
                {
                    await _dam!.SetTextFieldsAsync(
                        entry.AssetId,
                        new Dictionary<string, string>
                        {
                            [_damPathFieldId!] = sitecorePath,
                            [_damGuidFieldId!] = guidText
                        },
                        cancellationToken);
                }
                catch (DamApiException ex) when (ex.IsNotFound)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"In DAM as {entry.AssetId}, but setting Sitecore Path/GUID failed (retried on next run): {ex.Message}", ex);
                }

                fieldsWritten = true;
            }

            if (!entry.FieldsSet || fieldsWritten || entry.SitecorePath != sitecorePath)
            {
                entry = WithChanges(entry, fieldsSet: true, sitecorePath: sitecorePath);
                idMap.UpsertDamAsset(entry);
            }
        }
        catch (DamApiException ex) when (ex.IsNotFound && fromIdMap && retryIfStale)
        {
            // The ID map points at an asset that was deleted in the DAM: forget it and start again.
            _log.Warning("DAM asset {AssetId} for {Path} no longer exists; looking it up again", entry.AssetId, sitecorePath);
            idMap.RemoveDamAsset(mediaId);
            var again = await EnsureDamAssetAsync(mediaId, sitecorePath, title, options, idMap, cancellationToken, retryIfStale: false);
            return again is null ? null : again with { Note = $"previous DAM asset {entry.AssetId} no longer existed" };
        }

        return new DamEnsureOutcome(entry, uploaded, linked, moved, fieldsWritten, note);
    }

    private static DamAssetEntry RecordDamAsset(
        IdMapStore idMap,
        Guid mediaId,
        string assetId,
        string assetType,
        string? url,
        string sitecorePath,
        bool fieldsSet,
        string? folderId)
    {
        var entry = new DamAssetEntry
        {
            SitecoreItemId = mediaId,
            AssetId = assetId,
            AssetType = assetType,
            Url = url,
            SitecorePath = sitecorePath,
            FieldsSet = fieldsSet,
            FolderId = folderId,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        idMap.UpsertDamAsset(entry);
        idMap.Upsert(new IdMapEntry
        {
            SitecoreItemId = mediaId,
            OptimizelyKey = DamReference.For(assetType, assetId),
            ContentType = $"dam:{assetType}",
            SourcePath = sitecorePath,
            TargetPath = "DAM",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        return entry;
    }

    private static DamAssetEntry WithChanges(
        DamAssetEntry entry,
        string? folderId = null,
        bool? fieldsSet = null,
        string? sitecorePath = null) => new()
    {
        SitecoreItemId = entry.SitecoreItemId,
        AssetId = entry.AssetId,
        AssetType = entry.AssetType,
        Url = entry.Url,
        SitecorePath = sitecorePath ?? entry.SitecorePath,
        FieldsSet = fieldsSet ?? entry.FieldsSet,
        FolderId = folderId ?? entry.FolderId,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private async Task<MigrationItemResult> MigrateContentAsync(
        SitecoreItemDto item,
        IReadOnlyDictionary<Guid, SitecoreItemDto> byId,
        MigrationOptions options,
        MappingIndex index,
        IdMapStore idMap,
        int pass,
        CancellationToken cancellationToken)
    {
        var typeMap = index.Find(item);
        if (typeMap is null)
        {
            if (options.Mapping.Defaults.SkipUnmappedTemplates)
            {
                return new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    Status = MigrationItemStatus.Skipped,
                    Message = $"Skipped unmapped template '{item.TemplateName}'"
                };
            }

            return Fail(item, null, $"No 1:1 type mapping for template '{item.TemplateName}' ({item.TemplateId})");
        }

        // Items below an ancestor whose type says skipDescendants (e.g. a product page migrated as one block).
        var skippingAncestor = byId.Values
            .Where(p => item.Path.StartsWith(p.Path + "/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Path.Length)
            .FirstOrDefault(p => index.Find(p)?.SkipDescendants == true);
        if (skippingAncestor is not null)
        {
            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                Status = MigrationItemStatus.Skipped,
                Message = $"Skipped: below {skippingAncestor.Path} ({index.Find(skippingAncestor)!.OptimizelyContentType}), whose child items are not migrated"
            };
        }

        // A component used as a page's local datasource goes into that page's content area, not on its own.
        if (string.Equals(typeMap.CreateAs, "component", StringComparison.OrdinalIgnoreCase) &&
            _inlineDatasources.TryGetValue(item.Path, out var hostPage))
        {
            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                Status = MigrationItemStatus.Skipped,
                Message = $"Placed inline on page {hostPage}"
            };
        }

        // A child of a block that lists its children (carousel slide, panel, accordion item…) goes into that block:
        // as a shared block in a folder named after the block when the list is a content area, otherwise inline.
        SitecoreItemDto? sharedListParent = null;
        if (string.Equals(typeMap.CreateAs, "component", StringComparison.OrdinalIgnoreCase) &&
            ListParentOf(item, byId, index) is { } listOwner)
        {
            var sharedList = await SharedChildListAsync(listOwner, index, cancellationToken);
            if (sharedList is not null && (sharedList.AllowedTypes.Count == 0
                    || sharedList.AllowedTypes.Contains(typeMap.OptimizelyContentType, StringComparer.OrdinalIgnoreCase)))
                sharedListParent = listOwner;
        }

        if (sharedListParent is null && string.Equals(typeMap.CreateAs, "component", StringComparison.OrdinalIgnoreCase) &&
            ListParentOf(item, byId, index) is { } inlineParent)
        {
            var listParent = inlineParent;
            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                Status = MigrationItemStatus.Skipped,
                Message = $"Placed inside {listParent.Path} ({index.Find(listParent)!.OptimizelyContentType})"
            };
        }

        // Re-fetch with inheritance flatten only for mapped items (subtree walk stays lightweight).
        item = await GetFullItemAsync(item, cancellationToken);

        // Incomplete field maps used to hard-fail every product (Created=0). Warn and continue
        // so mapped fields still migrate; unmapped valued fields are listed in the result message.
        var coverageWarning = ValidateFieldCoverage(item, typeMap, index);
        if (coverageWarning is not null)
            _log.Warning("{Warning}", coverageWarning);

        var existingKey = idMap.GetOptimizelyKey(item.Id);
        var isFolder = string.Equals(typeMap.CreateAs, "folder", StringComparison.OrdinalIgnoreCase);
        if (_languageLocale is { } languageLocale)
            return await MigrateLanguageVersionAsync(item, typeMap, existingKey, isFolder, languageLocale, index, idMap, options, cancellationToken);
        if (options.DryRun)
        {
            var layoutNote = "";
            if (!string.IsNullOrWhiteSpace(typeMap.LayoutContentArea))
            {
                try
                {
                    var layout = await BuildLayoutComponentsAsync(item, typeMap.LayoutContentArea!, index, idMap, options, cancellationToken);
                    layoutNote = " " + layout.Summary;
                }
                catch (Exception ex)
                {
                    layoutNote = $" Layout could not be read: {ex.Message}";
                }
            }

            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                OptimizelyKey = existingKey,
                Status = MigrationItemStatus.DryRun,
                Message = (coverageWarning is null
                    ? $"Dry-run: {item.Path} → {typeMap.OptimizelyContentType}."
                    : $"Dry-run: {item.Path} → {typeMap.OptimizelyContentType}. {coverageWarning}") + layoutNote
                    + (sharedListParent is null ? ""
                        : $" Shared block in folder '{NameOf(sharedListParent)}', added to the list of {sharedListParent.Path}.")
                    + (sharedListParent is null && PageFolderOf(item) is { } pageFolder
                        && _pageFolderPaths.TryGetValue(pageFolder, out var folderPath)
                        ? $" Shared block in folder '{folderPath}'." : "")
            };
        }

        try
        {
            // Child of a block with a content-area list: it goes into the folder named after that block.
            string? sharedFolderKey = null;
            if (sharedListParent is not null)
            {
                sharedFolderKey = await EnsureChildFolderAsync(sharedListParent, byId, index, idMap, options, cancellationToken);
                if (sharedFolderKey is null)
                    return Fail(item, typeMap.OptimizelyContentType,
                        $"{sharedListParent.Path} is not in the CMS, so its folder for child blocks could not be made.");
            }

            // Not in the id map (for example the id map was cleared or is from another machine):
            // reuse an item with the same type and name that already exists in the target container.
            if (string.IsNullOrEmpty(existingKey))
            {
                var found = await FindExistingInContainerAsync(item, typeMap, byId, index, idMap, options, cancellationToken, sharedFolderKey);
                if (found is not null)
                {
                    existingKey = found;
                    idMap.Upsert(new IdMapEntry
                    {
                        SitecoreItemId = item.Id,
                        OptimizelyKey = found,
                        ContentType = typeMap.OptimizelyContentType,
                        SourcePath = item.Path,
                        TargetPath = options.Paths.OptimizelyTargetPathLabel,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                    Report($"Found existing {typeMap.OptimizelyContentType} for {item.Path} → {found}; not creating it again.");
                }
            }

            // An item that would be skipped is not sent to the CMS, so check it still exists:
            // if it was deleted (for example its parent page was deleted), create it again.
            if (!string.IsNullOrEmpty(existingKey) && (isFolder || !options.OverwriteExisting)
                && !await _optimizely.ContentExistsAsync(existingKey, cancellationToken))
            {
                _log.Warning("Mapped Opti key {Key} for {Path} was deleted in the CMS; creating it again", existingKey, item.Path);
                idMap.Remove(item.Id);
                existingKey = await FindExistingInContainerAsync(item, typeMap, byId, index, idMap, options, cancellationToken, sharedFolderKey);
                if (existingKey is not null)
                    idMap.Upsert(new IdMapEntry
                    {
                        SitecoreItemId = item.Id,
                        OptimizelyKey = existingKey,
                        ContentType = typeMap.OptimizelyContentType,
                        SourcePath = item.Path,
                        TargetPath = options.Paths.OptimizelyTargetPathLabel,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
            }

            var containerKey = sharedFolderKey ?? (string.IsNullOrWhiteSpace(typeMap.TargetContainerKey)
                ? ResolveContainerKey(item, byId, idMap, index, options.Paths.OptimizelyTargetContainerKey)
                : typeMap.TargetContainerKey.Trim());
            var notes = new List<string>();

            // The block is tracked somewhere else, but the folder it belongs in already has an untracked block of
            // the same type and name (made by hand or by a run on another machine): use that one instead of moving
            // a second copy in next to it.
            if (!string.IsNullOrEmpty(existingKey) && !string.IsNullOrEmpty(containerKey)
                && !string.Equals(typeMap.CreateAs, "page", StringComparison.OrdinalIgnoreCase))
            {
                var twin = await FindExistingInContainerAsync(item, typeMap, byId, index, idMap, options, cancellationToken, containerKey);
                if (twin is not null && !string.Equals(twin, existingKey, StringComparison.OrdinalIgnoreCase))
                {
                    var currentContainer = await _optimizely.GetContainerAsync(existingKey, cancellationToken);
                    if (string.Equals(currentContainer, containerKey, StringComparison.OrdinalIgnoreCase))
                        notes.Add($"Duplicate: another {typeMap.OptimizelyContentType} '{twin}' with this name is in the same folder and is not tracked; delete the one you do not want.");
                    else
                    {
                        notes.Add($"Used the {typeMap.OptimizelyContentType} already in {containerKey} ({twin}) instead of moving {existingKey} there; {existingKey} is no longer used by the migrator, delete it after re-running the pages that use it.");
                        existingKey = twin;
                        idMap.Upsert(new IdMapEntry
                        {
                            SitecoreItemId = item.Id,
                            OptimizelyKey = twin,
                            ContentType = typeMap.OptimizelyContentType,
                            SourcePath = item.Path,
                            TargetPath = options.Paths.OptimizelyTargetPathLabel,
                            UpdatedAt = DateTimeOffset.UtcNow
                        });
                    }
                }
            }

            // Moved in Sitecore (or migrated under another parent earlier): put it under the right parent,
            // also when the item itself is not updated (folders, or overwrite off).
            if (!string.IsNullOrEmpty(existingKey))
                await MoveUnderParentIfNeededAsync(item, existingKey, containerKey, idMap, notes, cancellationToken,
                    alwaysMove: sharedFolderKey is not null || PageFolderOf(item) is not null);
            if (sharedListParent is not null)
                notes.Add($"In folder '{NameOf(sharedListParent)}', in the list of {sharedListParent.Path}.");

            if (!string.IsNullOrEmpty(existingKey) && (isFolder || !options.OverwriteExisting))
            {
                var moveNote = notes.Count == 0 ? "" : " " + string.Join(" ", notes);
                return new MigrationItemResult
                {
                    SitecoreId = item.Id,
                    SitecorePath = item.Path,
                    TemplateName = item.TemplateName,
                    OptimizelyContentType = typeMap.OptimizelyContentType,
                    OptimizelyKey = existingKey,
                    Status = MigrationItemStatus.Skipped,
                    Message = isFolder
                        ? $"Folder already mapped: {item.Path} → {existingKey}{moveNote}"
                        : $"Skipped existing item: {item.Path} → {existingKey}{moveNote}"
                };
            }

            var properties = await BuildPropertiesAsync(item, typeMap, index, idMap, options, cancellationToken, notes);
            var noteText = notes.Count == 0 ? "" : " " + string.Join(" ", notes);

            if (!string.IsNullOrEmpty(existingKey))
            {
                try
                {
                    var key = existingKey;
                    var updated = await SaveDroppingMissingReferencesAsync(
                        () => _optimizely.UpdateContentAsync(
                            key,
                            options.Optimizely.Locale,
                            item.DisplayName,
                            properties,
                            cancellationToken),
                        properties,
                        notes,
                        item.Path,
                        cancellationToken);
                    // After the save: references left out are missing here, so Pass C sends them again.
                    _savedFingerprints[updated.Key] = Fingerprint(properties);
                    noteText = notes.Count == 0 ? "" : " " + string.Join(" ", notes);

                    idMap.Upsert(new IdMapEntry
                    {
                        SitecoreItemId = item.Id,
                        OptimizelyKey = updated.Key,
                        ContentType = typeMap.OptimizelyContentType,
                        SourcePath = item.Path,
                        TargetPath = options.Paths.OptimizelyTargetPathLabel,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });

                    return new MigrationItemResult
                    {
                        SitecoreId = item.Id,
                        SitecorePath = item.Path,
                        TemplateName = item.TemplateName,
                        OptimizelyContentType = typeMap.OptimizelyContentType,
                        OptimizelyKey = updated.Key,
                        Status = MigrationItemStatus.Updated,
                        Message = $"Updated: {item.Path}{noteText}"
                    };
                }
                catch (Exception updateEx) when (IsMissingOptimizelyContent(updateEx))
                {
                    // Stale id-map (item deleted in Opti or wrong env) — drop and create again.
                    _log.Warning(
                        updateEx,
                        "Mapped Opti key {Key} inaccessible for {Path}; recreating",
                        existingKey,
                        item.Path);
                    idMap.Remove(item.Id);
                    existingKey = null;
                }
            }

            var created = await SaveDroppingMissingReferencesAsync(
                () => _optimizely.CreateContentAsync(new OptimizelyCreateContentRequest
                {
                    ContentType = typeMap.OptimizelyContentType,
                    Container = containerKey,
                    DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName,
                    Locale = options.Optimizely.Locale,
                    Properties = properties,
                    IsFolder = isFolder
                }, cancellationToken),
                properties,
                notes,
                item.Path,
                cancellationToken);
            _savedFingerprints[created.Key] = Fingerprint(properties);
            noteText = notes.Count == 0 ? "" : " " + string.Join(" ", notes);

            idMap.Upsert(new IdMapEntry
            {
                SitecoreItemId = item.Id,
                OptimizelyKey = created.Key,
                ContentType = typeMap.OptimizelyContentType,
                SourcePath = item.Path,
                TargetPath = options.Paths.OptimizelyTargetPathLabel,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            return new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                OptimizelyContentType = typeMap.OptimizelyContentType,
                OptimizelyKey = created.Key,
                Status = MigrationItemStatus.Created,
                Message = $"Created: {item.Path} → {created.Key}{noteText}"
            };
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Content migration failed for {Path}", item.Path);
            return Fail(item, typeMap.OptimizelyContentType, ex.Message);
        }
    }

    /// <summary>
    /// A language pass: adds the item's version in <paramref name="locale"/> to the CMS item the main language made.
    /// Only the CMS properties that are localized are sent; the others have one value for all languages, which the
    /// main language set. Folders have no languages, and items without a version in the language are left as they are.
    /// </summary>
    private async Task<MigrationItemResult> MigrateLanguageVersionAsync(
        SitecoreItemDto item,
        TypeMapping typeMap,
        string? existingKey,
        bool isFolder,
        string locale,
        MappingIndex index,
        IdMapStore idMap,
        MigrationOptions options,
        CancellationToken cancellationToken)
    {
        MigrationItemResult Row(MigrationItemStatus status, string message, bool own = true) => new()
        {
            SitecoreId = item.Id,
            SitecorePath = item.Path,
            TemplateName = item.TemplateName,
            OptimizelyContentType = typeMap.OptimizelyContentType,
            OptimizelyKey = existingKey,
            Status = status,
            Message = own ? $"{LanguageTag} {message}" : message
        };

        if (isFolder)
            return Row(MigrationItemStatus.Skipped, "Folders have no languages.", own: false);
        if (!HasLanguageVersion(item))
        {
            _noLanguageVersion++;
            return Row(MigrationItemStatus.Skipped, $"No {locale} version in Sitecore.", own: false);
        }

        var name = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName;
        if (string.IsNullOrEmpty(existingKey))
        {
            return options.DryRun && _mainHandled.Contains(item.Id)
                ? Row(MigrationItemStatus.DryRun, $"Dry-run: {item.Path} → {typeMap.OptimizelyContentType}: would add the {locale} version '{name}' (after {_mainLocale} creates the item).")
                : Row(MigrationItemStatus.Skipped, $"{item.Path} has a {locale} version, but it is not in the CMS ({_mainLocale} did not create it), so the {locale} version could not be added.");
        }

        if (!options.OverwriteExisting && !_mainCreated.Contains(item.Id))
            return Row(MigrationItemStatus.Skipped,
                $"{item.Path} was already in the CMS before this run, so its {locale} version is left as it is. Tick 'Overwrite existing items' to add or update it.", own: false);

        var schema = await CmsSchemaAsync(typeMap.OptimizelyContentType, cancellationToken);
        var localized = schema is { Exists: true }
            ? schema.Properties.Where(p => p.Value.IsLocalized).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        if (options.DryRun)
        {
            var mapped = typeMap.Fields.Select(f => f.Optimizely).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var own = localized is null ? mapped.Count : mapped.Count(localized.Contains);
            return Row(MigrationItemStatus.DryRun,
                $"Dry-run: {item.Path} → {existingKey}: would add the {locale} version '{name}'"
                + (localized is null ? "." : $" with {own} of {mapped.Count} mapped propert{(mapped.Count == 1 ? "y" : "ies")} (the others are not localized in the CMS, so all languages share the {_mainLocale} value)."));
        }

        try
        {
            var notes = new List<string>();
            var all = await BuildPropertiesAsync(item, typeMap, index, idMap, options, cancellationToken, notes);
            var properties = localized is null ? all
                : all.Where(p => localized.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var shared = all.Count - properties.Count;
            if (shared > 0)
                notes.Add($"{shared} propert{(shared == 1 ? "y is" : "ies are")} not localized in the CMS, so {(shared == 1 ? "it keeps" : "they keep")} the {_mainLocale} value.");

            var key = existingKey;
            var saved = await SaveDroppingMissingReferencesAsync(
                () => _optimizely.UpdateLanguageVersionAsync(key, locale, name, properties, cancellationToken),
                properties,
                notes,
                item.Path,
                cancellationToken);
            var noteText = notes.Count == 0 ? "" : " " + string.Join(" ", notes);
            return Row(MigrationItemStatus.Updated, $"Added the {locale} version '{name}': {item.Path} → {saved.Key}.{noteText}");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "{Locale} version failed for {Path}", locale, item.Path);
            return Row(MigrationItemStatus.Failed, $"{locale} version failed: {ex.Message}");
        }
    }

    private static string? ValidateFieldCoverage(SitecoreItemDto item, TypeMapping typeMap, MappingIndex index)
    {
        var mapped = typeMap.Fields
            .Select(f => f.Sitecore)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unmapped = item.Fields.Keys
            .Where(name => !index.IsIgnoredField(typeMap, name))
            .Where(name => !mapped.Contains(name))
            .Where(name => !string.IsNullOrWhiteSpace(item.Fields[name].Value))
            .ToList();

        if (unmapped.Count == 0)
            return null;

        return $"1:1 field mapping incomplete for '{item.TemplateName}' " +
               $"(include inherited base-template fields on this type map). " +
               $"Unmapped fields with values: {string.Join(", ", unmapped)}";
    }

    /// <summary>The field named after the last '/' of <paramref name="childPath"/>, read from the child item at the
    /// path before it (relative to <paramref name="item"/>); null when the child or field does not exist.</summary>
    private async Task<SitecoreFieldValue?> ChildFieldAsync(SitecoreItemDto item, string childPath, CancellationToken cancellationToken)
    {
        var slash = childPath.LastIndexOf('/');
        var child = await CachedItemByPathAsync(item.Path.TrimEnd('/') + "/" + childPath[..slash].Trim('/'), cancellationToken);
        if (child is null)
            return null;
        var fieldName = childPath[(slash + 1)..];
        var full = child.Fields.Count > 0 && (_fallbackLanguage is null || HasLanguageVersion(child))
            ? child
            : await GetFullItemAsync(child, cancellationToken);
        return full.Fields.FirstOrDefault(kv => string.Equals(kv.Key, fieldName, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private async Task<Dictionary<string, object?>> BuildPropertiesAsync(
        SitecoreItemDto item,
        TypeMapping typeMap,
        MappingIndex index,
        IdMapStore idMap,
        MigrationOptions options,
        CancellationToken cancellationToken,
        List<string>? notes = null,
        bool includeLayout = true)
    {
        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var fieldMap in typeMap.Fields)
        {
            if (!item.Fields.TryGetValue(fieldMap.Sitecore, out var fieldValue))
            {
                // Case-insensitive fallback
                fieldValue = item.Fields.FirstOrDefault(kv =>
                    string.Equals(kv.Key, fieldMap.Sitecore, StringComparison.OrdinalIgnoreCase)).Value;
            }

            // "Child/Field": a field of a child item, e.g. "Img/Image" (Split Width Hero keeps its main image
            // in a child item named Img).
            if (fieldValue is null && fieldMap.Sitecore.Contains('/') && !ChildItemsKind.Is(fieldMap.Kind))
                fieldValue = await ChildFieldAsync(item, fieldMap.Sitecore, cancellationToken);

            if (ChildItemsKind.Is(fieldMap.Kind))
            {
                var children = await BuildChildItemsAsync(item, fieldMap, index, idMap, options, notes, cancellationToken);
                if (children.Count > 0)
                    properties[fieldMap.Optimizely] = children;
                continue;
            }

            if (string.Equals(fieldMap.Kind, "pageMediaLink", StringComparison.OrdinalIgnoreCase))
            {
                var damLink = await FindPageMediaLinkAsync(item, options, idMap, notes, cancellationToken);
                if (damLink is not null)
                    properties[fieldMap.Optimizely] = damLink;
                continue;
            }

            if (string.Equals(fieldMap.Kind, "itemUrl", StringComparison.OrdinalIgnoreCase))
                fieldValue = new SitecoreFieldValue(fieldMap.Sitecore, "itemUrl", item.Path, item.Path); // built from the item, not a field
            else if (fieldValue is null || string.IsNullOrEmpty(fieldValue.Name))
                continue;

            var transformer = FieldTransformerRegistry.Get(fieldMap.Kind);
            var ctx = new FieldTransformContext
            {
                Item = item,
                FieldMapping = fieldMap,
                ResolveOptimizelyKey = idMap.GetOptimizelyKey,
                ResolveMediaUrl = mediaId => idMap.GetDamAsset(mediaId)?.Url,
                RewriteRichTextMediaLinks = options.UseDam,
                ResolveMediaIdByPathAsync = path => ResolveMediaIdByPathAsync(path, cancellationToken),
                ResolveItemAsync = id => CachedItemByIdAsync(id, cancellationToken),
                ResolveItemByPathAsync = path => CachedItemByPathAsync(path, cancellationToken),
                ResolveOrUploadMediaAsync = async mediaId =>
                {
                    var existing = idMap.GetOptimizelyKey(mediaId);
                    if (!string.IsNullOrEmpty(existing) && !options.UseDam)
                        return existing;

                    // A DAM asset in the ID map may have been deleted in the DAM since: check it (once per run)
                    // and upload it again when it is gone, instead of sending a reference the CMS rejects.
                    if (options.UseDam && _damChecked.TryGetValue(mediaId, out var checkedRef))
                        return checkedRef;
                    if (options.UseDam && options.DryRun && idMap.GetDamAsset(mediaId) is not null && !string.IsNullOrEmpty(existing))
                        return existing;

                    if (options.DryRun)
                        return null;

                    if (options.UseDam)
                    {
                        try
                        {
                            // Media referenced from a field but outside the migrated subtree: look up its path.
                            var mediaItem = await CachedItemByIdAsync(mediaId, cancellationToken);
                            var mediaPath = mediaItem?.Path ?? $"(media:{mediaId})";
                            var outcome = await EnsureDamAssetAsync(mediaId, mediaPath, mediaItem?.DisplayName, options, idMap, cancellationToken);
                            var reference = outcome is null ? null : DamReference.For(outcome.Entry.AssetType, outcome.Entry.AssetId);
                            _damChecked[mediaId] = reference;
                            return reference;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _log.Warning(ex, "Skipping media {MediaId}; DAM upload failed", mediaId);
                            return null;
                        }
                    }

                    var binary = await _sitecore.DownloadMediaAsync(mediaId, cancellationToken);
                    if (binary is null)
                        return null;

                    OptimizelyMediaUploadResult upload;
                    try
                    {
                        upload = await _optimizely.UploadMediaAsync(
                            binary.FileName,
                            binary.ContentType,
                            binary.Data,
                            options.Paths.OptimizelyTargetContainerKey,
                            cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        // Cloudflare or the API blocked this file. Omit the image and keep the item.
                        _log.Warning(ex, "Skipping media {MediaId} ({File}); upload failed", mediaId, binary.FileName);
                        return null;
                    }

                    idMap.Upsert(new IdMapEntry
                    {
                        SitecoreItemId = mediaId,
                        OptimizelyKey = upload.Key,
                        ContentType = "media",
                        SourcePath = $"(media:{mediaId})",
                        TargetPath = options.Paths.OptimizelyTargetPathLabel,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                    return upload.Key;
                }
            };

            var value = await transformer.TransformAsync(fieldValue, ctx, cancellationToken);
            value = WithoutDamReferencesInContentReference(fieldMap, value, notes);
            value = DamLinksAsMedia(value);
            // Link text kept in a separate Sitecore field (e.g. "Button Text" next to "Button Link").
            if (!string.IsNullOrWhiteSpace(fieldMap.LinkTextFrom) && value is Dictionary<string, object?> linkValue
                && (!linkValue.TryGetValue("text", out var existingText) || string.IsNullOrWhiteSpace(existingText as string))
                && item.Fields.FirstOrDefault(kv => string.Equals(kv.Key, fieldMap.LinkTextFrom, StringComparison.OrdinalIgnoreCase)).Value is { } textField
                && !string.IsNullOrWhiteSpace(textField.Value))
                linkValue["text"] = textField.Value.Trim();
            // A list of images in a content area (e.g. LogoCarousel.images): each image is sent as { "reference": … }.
            // The CMS refuses DAM assets in a content area ("External content source cannot be used in a content area").
            if (string.Equals(fieldMap.Kind, "mediaContentArea", StringComparison.OrdinalIgnoreCase) && value is IEnumerable<string> images)
            {
                var all = images.ToList();
                var kept = all.Where(r => !IsDamContentReference(r)).ToList();
                if (kept.Count < all.Count)
                    notes?.Add($"Left out {all.Count - kept.Count} DAM image(s) from '{fieldMap.Optimizely}': the CMS does not allow DAM assets in a content area (change the property to a Content Reference list to keep them).");
                value = kept.Count == 0 ? null : kept.Select(r => (object)new Dictionary<string, object?> { ["reference"] = r }).ToList();
            }
            // Dropdown: use the CMS option that matches the Sitecore value (#ffffff = #fff, case ignored); leave it
            // out when the CMS has no such option, instead of failing the whole item.
            if (string.Equals(fieldMap.Kind, "dropdown", StringComparison.OrdinalIgnoreCase) && value is string choice)
            {
                var schema = await CmsSchemaAsync(typeMap.OptimizelyContentType, cancellationToken);
                if (schema is not null && schema.Properties.TryGetValue(fieldMap.Optimizely, out var prop) && prop.Choices.Count > 0)
                {
                    var match = MatchChoice(choice, prop.Choices);
                    if (match is null)
                        notes?.Add($"{fieldMap.Optimizely}: '{choice}' is not one of the CMS options, so it was left empty.");
                    value = match;
                }
            }
            // References to a content type the CMS property does not allow (for example a News date folder in
            // a property that only takes the News listing page): leave those out instead of failing the whole item.
            if (value is not null && ReferenceKinds.Contains(fieldMap.Kind))
                value = await WithoutDisallowedReferencesAsync(typeMap.OptimizelyContentType, fieldMap.Optimizely, value, notes, cancellationToken);
            if (value is not null)
                properties[fieldMap.Optimizely] = value;
        }

        // Page layout: the components placed on the Sitecore page go into the mapped content area.
        if (includeLayout && !string.IsNullOrWhiteSpace(typeMap.LayoutContentArea))
        {
            var layout = await BuildLayoutComponentsAsync(item, typeMap.LayoutContentArea!, index, idMap, options, cancellationToken);
            if (layout.Items.Count > 0)
                properties[typeMap.LayoutContentArea!] = layout.Items;
            notes?.Add(layout.Summary);
        }

        // Properties the CMS already rejected for this type in this run are not sent again.
        if (_undefinedByType.TryGetValue(typeMap.OptimizelyContentType, out var undefined))
        {
            var dropped = undefined.Where(properties.Remove).ToList();
            if (dropped.Count > 0)
                notes?.Add($"Left out {string.Join(", ", dropped.Select(d => $"'{d}'"))}: the CMS content type does not have this property (update the mapping or the CMS type).");
        }

        return properties;
    }

    private static readonly HashSet<string> ReferenceKinds =
        new(StringComparer.OrdinalIgnoreCase) { "contentReference", "contentReferenceList", "contentArea" };

    private readonly Dictionary<string, string?> _contentTypeByKey = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The value without references to CMS items whose content type the property does not allow. A reference
    /// whose type cannot be read is kept (the CMS decides). Returns null when nothing is left.
    /// </summary>
    private async Task<object?> WithoutDisallowedReferencesAsync(
        string contentType, string propertyName, object value, List<string>? notes, CancellationToken cancellationToken)
    {
        var schema = await CmsSchemaAsync(contentType, cancellationToken);
        if (schema is null || !schema.Properties.TryGetValue(propertyName, out var property) || property.AllowedTypes.Count == 0)
            return value;

        async Task<string?> DisallowedTypeAsync(string reference)
        {
            if (!reference.StartsWith("cms://content/", StringComparison.OrdinalIgnoreCase) || IsDamContentReference(reference))
                return null;
            var key = reference["cms://content/".Length..].Split('/', '?', '#')[0];
            if (string.IsNullOrEmpty(key))
                return null;
            if (!_contentTypeByKey.TryGetValue(key, out var type))
            {
                try { type = await _optimizely.GetContentTypeAsync(key, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { type = null; }
                _contentTypeByKey[key] = type;
            }
            return string.IsNullOrEmpty(type) || property.AllowedTypes.Contains(type, StringComparer.OrdinalIgnoreCase) ? null : type;
        }

        static string? ReferenceOf(object? entry) => entry switch
        {
            string s => s,
            Dictionary<string, object?> d when d.TryGetValue("reference", out var r) => r as string,
            _ => null
        };

        var left = new List<string>();
        object? result;
        if (value is string single)
        {
            var type = await DisallowedTypeAsync(single);
            if (type is not null)
                left.Add(type);
            result = type is null ? single : null;
        }
        else if (value is System.Collections.IEnumerable list)
        {
            var kept = new List<object?>();
            foreach (var entry in list)
            {
                var reference = ReferenceOf(entry);
                var type = reference is null ? null : await DisallowedTypeAsync(reference);
                if (type is null)
                    kept.Add(entry);
                else
                    left.Add(type);
            }
            result = kept.Count == 0 ? null
                : value is List<string> ? kept.Cast<string>().ToList()
                : kept;
        }
        else
            return value;

        if (left.Count > 0)
            notes?.Add($"{propertyName}: left out {left.Count} reference(s) to {string.Join(", ", left.Distinct(StringComparer.OrdinalIgnoreCase))}; " +
                       $"the CMS property only allows {string.Join(", ", property.AllowedTypes)}.");
        return result;
    }

    /// <summary>
    /// childComponents / childContent: the item's Sitecore children with a component mapping become
    /// entries of the parent's list property, in Sitecore order (see <see cref="ChildItemsKind"/>).
    /// </summary>
    /// <summary>CMS content type definitions, read once per run (null when they cannot be read).</summary>
    private readonly Dictionary<string, OptimizelyTypeSchema?> _schemas = new(StringComparer.OrdinalIgnoreCase);

    private async Task<OptimizelyTypeSchema?> CmsSchemaAsync(string key, CancellationToken cancellationToken)
    {
        if (!_schemas.TryGetValue(key, out var schema))
        {
            try { schema = await _optimizely.GetContentTypeSchemaAsync(key, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { schema = null; }
            _schemas[key] = schema;
        }
        return schema;
    }

    private async Task<List<object>> BuildChildItemsAsync(
        SitecoreItemDto parent,
        FieldMapping fieldMap,
        MappingIndex index,
        IdMapStore idMap,
        MigrationOptions options,
        List<string>? notes,
        CancellationToken cancellationToken)
    {
        var entries = new List<object>();
        var notMapped = new List<string>();
        var skippedChildren = new List<string>();
        var selected = ChildItemsKind.IsSelected(fieldMap.Kind);
        var typed = selected || string.Equals(fieldMap.Kind, "childComponents", StringComparison.OrdinalIgnoreCase);

        // The CMS property decides the entry format: a list of "content" needs each entry's contentType, a list of
        // "component" must not have it. Child block types the list does not allow are left out, not sent.
        var parentType = index.Find(parent)?.OptimizelyContentType;
        var property = parentType is null ? null
            : (await CmsSchemaAsync(parentType, cancellationToken))?.Properties.GetValueOrDefault(fieldMap.Optimizely);
        if (string.Equals(property?.ItemType, "content", StringComparison.OrdinalIgnoreCase))
            typed = false;
        else if (string.Equals(property?.ItemType, "component", StringComparison.OrdinalIgnoreCase))
            typed = true;
        var notAllowed = new List<string>();
        var linkCollection = string.Equals(property?.ItemType, "link", StringComparison.OrdinalIgnoreCase);
        var emptyLinks = new List<string>();
        var reshaped = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        // A content area of a block: the children are shared blocks in a folder named after the block, and the
        // list holds references to them. Children not in the CMS yet are added by Pass C once they are created.
        var shared = !selected && !linkCollection && await SharedChildListAsync(parent, index, cancellationToken) is not null;
        var pending = 0;

        foreach (var child in selected
                     ? await SelectedItemsAsync(parent, fieldMap.Sitecore, cancellationToken)
                     : await _sitecore.GetChildrenAsync(parent.Id, cancellationToken))
        {
            if (IsSkipped(child))
            {
                skippedChildren.Add(child.Name);
                continue;
            }

            var map = index.Find(child);
            if (map is null || !string.Equals(map.CreateAs, "component", StringComparison.OrdinalIgnoreCase))
            {
                notMapped.Add($"{child.Name} ({child.TemplateName})");
                continue;
            }

            if (!typed && property is { AllowedTypes.Count: > 0 }
                && !property.AllowedTypes.Contains(map.OptimizelyContentType, StringComparer.OrdinalIgnoreCase))
            {
                notAllowed.Add($"{child.Name} ({map.OptimizelyContentType})");
                continue;
            }

            if (linkCollection)
            {
                // A link collection holds plain links: each child gives the value of its link field.
                var linkField = map.Fields.FirstOrDefault(f => string.Equals(f.Kind, "link", StringComparison.OrdinalIgnoreCase));
                var linkItem = await GetFullItemAsync(child, cancellationToken);
                var linkProps = linkField is null ? null
                    : await BuildPropertiesAsync(linkItem, map, index, idMap, options, cancellationToken, notes: null, includeLayout: false);
                if (linkField is not null && linkProps!.TryGetValue(linkField.Optimizely, out var linkValue) && linkValue is not null)
                    entries.Add(linkValue);
                else
                    emptyLinks.Add(child.Name);
                continue;
            }

            if (shared)
            {
                var childKey = idMap.GetOptimizelyKey(child.Id);
                if (string.IsNullOrEmpty(childKey))
                    pending++;
                else
                    entries.Add(new Dictionary<string, object?> { ["reference"] = ContentReferenceFormat.Format(childKey) });
                continue;
            }

            var full = await GetFullItemAsync(child, cancellationToken);
            var props = await BuildPropertiesAsync(full, map, index, idMap, options, cancellationToken, notes: null, includeLayout: false);
            if (typed)
                await ShapeToItemTypeAsync(props, property, map.OptimizelyContentType, reshaped, cancellationToken);
            var wrapped =props.ToDictionary(kv => kv.Key, kv => (object?)new Dictionary<string, object?> { ["value"] = kv.Value });
            entries.Add(typed
                ? new Dictionary<string, object?> { ["properties"] = wrapped }
                : new Dictionary<string, object?>
                {
                    ["displayName"] = string.IsNullOrWhiteSpace(full.DisplayName) ? full.Name : full.DisplayName,
                    ["contentType"] = map.OptimizelyContentType,
                    ["properties"] = wrapped
                });
        }

        notes?.Add($"{fieldMap.Optimizely}: {entries.Count} {(linkCollection ? "link(s)" : "child item(s)")}" +
                   (emptyLinks.Count > 0 ? $"; no link value, left out: {string.Join(", ", emptyLinks)}" : "") +
                   (reshaped.Count > 0 ? $"; as {property!.ItemContentType}: {string.Join(", ", reshaped)}" : "") +
                   (shared ? $" as shared blocks in folder '{NameOf(parent)}'" : "") +
                   (pending > 0 ? $"; {pending} created in that folder and added after this item (Pass C)" : "") +
                   (notMapped.Count > 0 ? $"; not mapped, left out: {string.Join(", ", notMapped)}" : "") +
                   (skippedChildren.Count > 0 ? $"; skipped: {string.Join(", ", skippedChildren)}" : "") +
                   (notAllowed.Count > 0 ? $"; left out, the CMS list only allows {string.Join(", ", property!.AllowedTypes)}: {string.Join(", ", notAllowed)}" : "") +
                   ".");
        return entries;
    }

    /// <summary>
    /// A list whose items must be one block type (e.g. CarouselBanner.slides = CarouselBannerSlide) can hold Sitecore
    /// children mapped to another type (Carousel Slide → CarouselSlide). Their values are fitted to the list's type:
    /// properties it does not have are left out, and rich text going into a plain string property becomes its HTML.
    /// </summary>
    private async Task ShapeToItemTypeAsync(
        Dictionary<string, object?> props, OptimizelyPropertySchema? list, string childType,
        ISet<string> changes, CancellationToken cancellationToken)
    {
        if (list?.ItemContentType is not { Length: > 0 } itemType
            || string.Equals(itemType, childType, StringComparison.OrdinalIgnoreCase)
            || await CmsSchemaAsync(itemType, cancellationToken) is not { Properties.Count: > 0 } schema)
            return;

        foreach (var name in props.Keys.ToList())
        {
            var target = schema.Properties.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase));
            if (target.Value is null)
            {
                props.Remove(name);
                changes.Add($"left out {name}");
            }
            else if (string.Equals(target.Value.Type, "string", StringComparison.OrdinalIgnoreCase)
                     && props[name] is IDictionary<string, object?> rich && rich.TryGetValue("html", out var html))
            {
                props[name] = html?.ToString();
                changes.Add($"{name} as text");
            }
        }
    }

    /// <summary>selectedComponents: the items selected in a Multilist/Treelist field, in field order.</summary>
    private async Task<IReadOnlyList<SitecoreItemDto>> SelectedItemsAsync(
        SitecoreItemDto parent, string fieldName, CancellationToken cancellationToken)
    {
        var raw = parent.Fields.FirstOrDefault(kv => string.Equals(kv.Key, fieldName, StringComparison.OrdinalIgnoreCase)).Value;
        var value = raw?.RawValue ?? raw?.Value;
        var items = new List<SitecoreItemDto>();
        if (string.IsNullOrWhiteSpace(value))
            return items;

        foreach (var part in value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part.Trim('{', '}'), out var id) &&
                await CachedItemByIdAsync(id, cancellationToken) is { } selectedItem)
                items.Add(selectedItem);
        }

        return items;
    }

    /// <summary>
    /// The CMS property of a block that lists its Sitecore children when that property is a content area
    /// (array of "content"): its children become shared blocks referenced from it. Null when the children stay
    /// inline: the type does not say childBlocksInFolder, the parent is not a block, or the list is of one fixed block type.
    /// </summary>
    private async Task<OptimizelyPropertySchema?> SharedChildListAsync(
        SitecoreItemDto parent, MappingIndex index, CancellationToken cancellationToken)
    {
        var map = index.Find(parent);
        if (map is null || !map.ChildBlocksInFolder || !string.Equals(map.CreateAs, "component", StringComparison.OrdinalIgnoreCase))
            return null;
        var field = map.Fields.FirstOrDefault(f => ChildItemsKind.Is(f.Kind) && !ChildItemsKind.IsSelected(f.Kind));
        if (field is null)
            return null;
        var property = (await CmsSchemaAsync(map.OptimizelyContentType, cancellationToken))?.Properties.GetValueOrDefault(field.Optimizely);
        return string.Equals(property?.ItemType, "content", StringComparison.OrdinalIgnoreCase) ? property : null;
    }

    /// <summary>Folder for the child blocks of a list block, per CMS block key (made once per run).</summary>
    private readonly Dictionary<string, string> _childFolders = new(StringComparer.OrdinalIgnoreCase);

    private static string NameOf(SitecoreItemDto item) =>
        (string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName).Trim();

    /// <summary>
    /// The folder named after <paramref name="parent"/>, next to the parent block in the CMS: the existing one
    /// with that name, or a new one. Null when the parent block is not in the CMS.
    /// </summary>
    private async Task<string?> EnsureChildFolderAsync(
        SitecoreItemDto parent,
        IReadOnlyDictionary<Guid, SitecoreItemDto> byId,
        MappingIndex index,
        IdMapStore idMap,
        MigrationOptions options,
        CancellationToken cancellationToken)
    {
        var parentKey = idMap.GetOptimizelyKey(parent.Id);
        if (string.IsNullOrEmpty(parentKey))
            return null;
        if (_childFolders.TryGetValue(parentKey, out var cached))
            return cached;

        var parentMap = index.Find(parent);
        var container = await _optimizely.GetContainerAsync(parentKey, cancellationToken);
        if (string.IsNullOrEmpty(container))
            container = string.IsNullOrWhiteSpace(parentMap?.TargetContainerKey)
                ? ResolveContainerKey(parent, byId, idMap, index, options.Paths.OptimizelyTargetContainerKey)
                : parentMap!.TargetContainerKey!.Trim();

        var name = NameOf(parent);
        IReadOnlyList<OptimizelyChildItem> siblings;
        try { siblings = await _optimizely.GetChildrenAsync(container, options.Optimizely.Locale, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { siblings = []; }

        var folderKey = siblings
            .Where(c => c.ContentType?.Contains("Folder", StringComparison.OrdinalIgnoreCase) == true)
            .FirstOrDefault(c => string.Equals(c.DisplayName?.Trim(), name, StringComparison.OrdinalIgnoreCase))?.Key;
        if (folderKey is null)
        {
            var created = await _optimizely.CreateContentAsync(new OptimizelyCreateContentRequest
            {
                ContentType = "SysContentFolder",
                Container = container,
                DisplayName = name,
                Locale = options.Optimizely.Locale,
                IsFolder = true
            }, cancellationToken);
            folderKey = created.Key;
            _containerChildren.Remove(container);
            Report($"Created folder '{name}' in {container} for the child blocks of {parent.Path} → {folderKey}");
        }

        _childFolders[parentKey] = folderKey;
        return folderKey;
    }

    /// <summary>'Data blocks into page folders': data folder path → its page's Shared Blocks folder key ("" in a dry run).</summary>
    private readonly Dictionary<string, string> _pageFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Data folder path → the folder path shown in results, e.g. "2016/01/20/Westpac".</summary>
    private readonly Dictionary<string, string> _pageFolderPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folder chain below the container ("2016/01/20/Westpac") → its CMS key, for this run.</summary>
    private readonly Dictionary<string, string> _pageFolderKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A page's own data folder: named "Data", or a template named "Data" / "… Data" (e.g. Page Data).</summary>
    internal static bool IsPageDataFolder(SitecoreItemDto item) =>
        string.Equals(item.Name, "Data", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(item.TemplateName ?? "", @"(^|\s)Data$", RegexOptions.IgnoreCase);

    /// <summary>The page data folder this item is inside (not the folder itself), or null.</summary>
    /// <summary>
    /// With 'Data blocks into page folders' and 'Also migrate the pages': a page (or bucket page) below the Sitecore
    /// path item. The path item itself and the data folders are not pages.
    /// </summary>
    private static bool IsPageForPageFolderMode(SitecoreItemDto item, MappingIndex index, MigrationOptions options, string sourceRootPath) =>
        options.Paths.AlsoMigratePages
        && !string.Equals(item.Path.TrimEnd('/'), sourceRootPath, StringComparison.OrdinalIgnoreCase)
        && !IsPageDataFolder(item) && !IsDataFolder(item)
        && string.Equals(index.Find(item)?.CreateAs, "page", StringComparison.OrdinalIgnoreCase);

    private static string? ParentPath(string path)
    {
        var slash = path.TrimEnd('/').LastIndexOf('/');
        return slash > 0 ? path[..slash] : null;
    }

    private string? PageFolderOf(SitecoreItemDto item)
    {
        string? best = null;
        foreach (var folder in _pageFolders.Keys)
        {
            if (item.Path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase) && (best is null || folder.Length < best.Length))
                best = folder;
        }
        return best;
    }

    /// <summary>
    /// The folder names for a page's data folder: the display names of the items from below the Sitecore path item
    /// down to the page, e.g. ["2016", "01", "20", "Westpac"]. Empty when the page is the Sitecore path item.
    /// </summary>
    public static IReadOnlyList<string> PageFolderNames(string dataFolderPath, string sourceRootPath, IReadOnlyDictionary<string, SitecoreItemDto> byPath)
    {
        var root = sourceRootPath.TrimEnd('/');
        var slash = dataFolderPath.TrimEnd('/').LastIndexOf('/');
        var page = slash > 0 ? dataFolderPath[..slash] : dataFolderPath;
        if (!page.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return [];

        var names = new List<string>();
        var path = root;
        foreach (var segment in page[(root.Length + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += "/" + segment;
            var name = byPath.TryGetValue(path, out var it) && !string.IsNullOrWhiteSpace(it.DisplayName) ? it.DisplayName : segment;
            names.Add(System.Net.WebUtility.HtmlDecode(name).Trim());
        }
        return names;
    }

    /// <summary>
    /// 'Data blocks into page folders': finds each page's data folder under the Sitecore path and makes (or finds)
    /// the folder chain for it under the container. Folders that already exist with the same name are reused.
    /// </summary>
    private async Task PreparePageFoldersAsync(
        IReadOnlyList<SitecoreItemDto> items,
        MappingIndex index,
        MigrationOptions options,
        CancellationToken cancellationToken)
    {
        var root = options.Paths.SitecoreSourcePath.TrimEnd('/');
        var container = options.Paths.OptimizelyTargetContainerKey.Trim();
        var byPath = new Dictionary<string, SitecoreItemDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
            byPath.TryAdd(it.Path.TrimEnd('/'), it);

        // Only a page's own data folder counts, not the folders inside it.
        var dataFolders = items
            .Where(i => index.Find(i) is null && IsPageDataFolder(i))
            .OrderBy(i => i.Path.Length)
            .ToList();
        var topMost = new List<SitecoreItemDto>();
        foreach (var folder in dataFolders)
        {
            if (!topMost.Any(t => folder.Path.StartsWith(t.Path + "/", StringComparison.OrdinalIgnoreCase)))
                topMost.Add(folder);
        }

        if (topMost.Count == 0)
        {
            Report($"'Data blocks into page folders': no page data folder (\"Data\" / \"Page Data\") under {root}; nothing to migrate.");
            return;
        }

        Report($"'Data blocks into page folders': {topMost.Count} page data folder(s) under {root}.");
        foreach (var folder in topMost)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var names = PageFolderNames(folder.Path, root, byPath);
            var shown = names.Count == 0 ? "(the container itself)" : string.Join("/", names);
            _pageFolderPaths[folder.Path] = shown;
            if (options.DryRun || _languageLocale is not null)
            {
                // A language pass makes no folders: the blocks are already in theirs (folders have no languages).
                _pageFolders[folder.Path] = "";
                if (_languageLocale is null)
                    Report($"Dry-run: blocks of {folder.Path} would go into folder {shown}.");
                continue;
            }

            var key = await EnsureFolderPathAsync(container, names, options, cancellationToken);
            _pageFolders[folder.Path] = key;
            Report($"Blocks of {folder.Path} → folder {shown} ({key}).");
        }
    }

    /// <summary>The folder at <paramref name="names"/> below <paramref name="container"/>, made where missing.</summary>
    private async Task<string> EnsureFolderPathAsync(
        string container, IReadOnlyList<string> names, MigrationOptions options, CancellationToken cancellationToken)
    {
        var current = container;
        var walked = "";
        foreach (var name in names)
        {
            walked = walked.Length == 0 ? name : walked + "/" + name;
            if (_pageFolderKeys.TryGetValue(walked, out var known))
            {
                current = known;
                continue;
            }

            if (!_containerChildren.TryGetValue(current, out var children))
            {
                children = await _optimizely.GetChildrenAsync(current, options.Optimizely.Locale, cancellationToken);
                _containerChildren[current] = children;
            }

            var existing = children
                .Where(c => c.ContentType?.Contains("Folder", StringComparison.OrdinalIgnoreCase) == true)
                .FirstOrDefault(c => string.Equals(System.Net.WebUtility.HtmlDecode(c.DisplayName ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
            string key;
            if (existing is not null)
            {
                key = existing.Key;
            }
            else
            {
                var created = await _optimizely.CreateContentAsync(new OptimizelyCreateContentRequest
                {
                    ContentType = "SysContentFolder",
                    Container = current,
                    DisplayName = name,
                    Locale = options.Optimizely.Locale,
                    IsFolder = true
                }, cancellationToken);
                key = created.Key;
                _containerChildren.Remove(current);
                Report($"Created folder '{name}' in {current} → {key}");
            }

            _pageFolderKeys[walked] = key;
            current = key;
        }
        return current;
    }

    /// <summary>The mapped parent whose child-list property holds this item, if any.</summary>
    private static SitecoreItemDto? ListParentOf(SitecoreItemDto item, IReadOnlyDictionary<Guid, SitecoreItemDto> byId, MappingIndex index)
    {
        var slash = item.Path.LastIndexOf('/');
        if (slash <= 0)
            return null;
        var parentPath = item.Path[..slash];
        var parent = byId.Values.FirstOrDefault(p => string.Equals(p.Path, parentPath, StringComparison.OrdinalIgnoreCase));
        return parent is not null && index.Find(parent)?.Fields.Any(f => ChildItemsKind.Is(f.Kind)) == true ? parent : null;
    }

    private static readonly HashSet<string> ContentReferenceKinds =
        new(StringComparer.OrdinalIgnoreCase) { "media", "mediaList", "mediaContentArea", "contentReference", "contentReferenceList" };

    /// <summary>
    /// A DAM image in a Content Reference property is written as cms://content/DamImageSource/{id}.
    /// graph://cmp/… is rejected with 400 ("Could not read value as contentReference").
    /// Other DAM files (video, PDF) still cannot be set on a Content Reference and are left out.
    /// URL properties keep the graph:// reference (see urlLink / mediaUrl).
    /// </summary>
    private static object? WithoutDamReferencesInContentReference(FieldMapping fieldMap, object? value, List<string>? notes)
    {
        if (value is null || !ContentReferenceKinds.Contains(fieldMap.Kind))
            return value;

        if (value is string single)
            return RewriteContentReference(fieldMap, [single], notes) is { Count: > 0 } one ? one[0] : null;

        if (value is IEnumerable<string> list)
        {
            var kept = RewriteContentReference(fieldMap, list, notes);
            return kept.Count == 0 ? null : kept;
        }

        return value;
    }

    /// <summary>
    /// Link and URL properties: a DAM file is written as cms://content/Dam…Source/{id} so the CMS link editor
    /// shows it as Media. graph://cmp/… was saved too, but the editor shows it as an External link.
    /// </summary>
    private static object? DamLinksAsMedia(object? value) => value switch
    {
        string s => DamReference.AsMediaLinkUrl(s),
        Dictionary<string, object?> link when link.TryGetValue("url", out var u) && u is string url
            => WithUrl(link, DamReference.AsMediaLinkUrl(url)),
        IEnumerable<string> list => list.Select(DamReference.AsMediaLinkUrl).ToList(),
        IEnumerable<object?> items => items.Select(DamLinksAsMedia).ToList(),
        _ => value
    };

    private static Dictionary<string, object?> WithUrl(Dictionary<string, object?> link, string url)
    {
        link["url"] = url;
        return link;
    }

    internal static bool IsDamContentReference(string? reference) =>
        reference is not null && (ContentReferenceFormat.IsDamReference(reference) || reference.StartsWith("cms://content/Dam", StringComparison.OrdinalIgnoreCase));

    /// <summary>The CMS dropdown option for a Sitecore value: exact, then ignoring case, then as a colour (#ffffff = #fff).</summary>
    public static string? MatchChoice(string value, IReadOnlyList<string> choices)
    {
        var v = value.Trim();
        return choices.FirstOrDefault(c => c == v)
            ?? choices.FirstOrDefault(c => string.Equals(c, v, StringComparison.OrdinalIgnoreCase))
            ?? (HexColour(v) is { } hex ? choices.FirstOrDefault(c => HexColour(c) == hex) : null);

        static string? HexColour(string s)
        {
            var m = Regex.Match(s.Trim(), "^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$");
            if (!m.Success) return null;
            var h = m.Groups[1].Value.ToLowerInvariant();
            return h.Length == 3 ? string.Concat(h.Select(ch => $"{ch}{ch}")) : h;
        }
    }

    private static List<string> RewriteContentReference(FieldMapping fieldMap, IEnumerable<string> values, List<string>? notes)
    {
        var kept = new List<string>();
        var dropped = 0;
        foreach (var value in values)
        {
            var image = DamReference.AsImageContentReference(value);
            if (image is not null)
            {
                kept.Add(image);
                continue;
            }

            if (ContentReferenceFormat.IsDamReference(value))
            {
                dropped++;
                continue;
            }

            kept.Add(value);
        }

        if (dropped > 0)
            notes?.Add($"{fieldMap.Optimizely}: {dropped} DAM file(s) not set (only DAM images can be linked on a Content Reference).");
        return kept;
    }

    private sealed record LayoutResult(List<object> Items, string Summary);

    /// <summary>
    /// Turns the page layout into content-area items, in page order. Components whose datasource
    /// lives under the page (local datasources) become inline blocks; shared datasources that are
    /// already migrated are referenced. Renderings without datasource, or with an unmapped template, are left out.
    /// </summary>
    private async Task<LayoutResult> BuildLayoutComponentsAsync(
        SitecoreItemDto page,
        string contentArea,
        MappingIndex index,
        IdMapStore idMap,
        MigrationOptions options,
        CancellationToken cancellationToken)
    {
        page = await GetFullItemAsync(page, cancellationToken);
        var renderings = SitecoreLayout.GetRenderings(FieldRaw(page, "__Renderings"), FieldRaw(page, "__Final Renderings"));

        var items = new List<object>();
        var placed = new List<string>();
        var notMapped = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<Guid>();

        foreach (var rendering in renderings.Where(r => r.Datasource is not null))
        {
            var ds = await ResolveDatasourceAsync(page, rendering.Datasource!, cancellationToken);
            if (ds is null)
            {
                missing.Add(rendering.Datasource!);
                continue;
            }

            if (!seen.Add(ds.Id))
                continue;

            var map = index.Find(ds);
            if (map is null || !string.Equals(map.CreateAs, "component", StringComparison.OrdinalIgnoreCase))
            {
                notMapped.Add($"{ds.Name} ({ds.TemplateName})");
                continue;
            }

            var isLocal = ds.Path.StartsWith(page.Path + "/", StringComparison.OrdinalIgnoreCase);
            var sharedKey = isLocal ? null : ContentReferenceFormat.Format(idMap.GetOptimizelyKey(ds.Id));
            if (sharedKey is not null && !ContentReferenceFormat.IsDamReference(sharedKey))
            {
                items.Add(new Dictionary<string, object?> { ["reference"] = sharedKey });
                placed.Add($"{ds.Name} (shared)");
                continue;
            }

            var full = await GetFullItemAsync(ds, cancellationToken);
            var props = await BuildPropertiesAsync(full, map, index, idMap, options, cancellationToken, notes: null, includeLayout: false);
            items.Add(new Dictionary<string, object?>
            {
                ["displayName"] = string.IsNullOrWhiteSpace(full.DisplayName) ? full.Name : full.DisplayName,
                ["contentType"] = map.OptimizelyContentType,
                ["properties"] = props.ToDictionary(kv => kv.Key, kv => (object?)new Dictionary<string, object?> { ["value"] = kv.Value })
            });
            placed.Add(full.Name);
        }

        var summary = $"{contentArea}: {items.Count} component(s)" + (placed.Count > 0 ? $" [{string.Join(", ", placed)}]" : "");
        if (notMapped.Count > 0)
            summary += $"; not mapped, left out: {string.Join(", ", notMapped)}";
        if (missing.Count > 0)
            summary += $"; datasource not found: {string.Join(", ", missing)}";
        return new LayoutResult(items, summary + ".");
    }

    /// <summary>
    /// Before Pass B: for pages whose type has a layout content area, note their local datasource
    /// items so they are placed inline on the page instead of being created on their own.
    /// </summary>
    private async Task FindInlineDatasourcesAsync(
        IReadOnlyList<SitecoreItemDto> contentItems,
        MappingIndex index,
        CancellationToken cancellationToken)
    {
        _inlineDatasources.Clear();
        var byId = contentItems.ToDictionary(i => i.Id);
        foreach (var page in contentItems)
        {
            var map = index.Find(page);
            if (string.IsNullOrWhiteSpace(map?.LayoutContentArea))
                continue;

            IReadOnlyList<LayoutRendering> renderings;
            try
            {
                var full = await GetFullItemAsync(page, cancellationToken);
                renderings = SitecoreLayout.GetRenderings(FieldRaw(full, "__Renderings"), FieldRaw(full, "__Final Renderings"));
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Could not read layout of {Path}", page.Path);
                continue;
            }

            foreach (var ds in renderings.Select(r => r.Datasource).OfType<string>())
            {
                string? path = null;
                if (ds.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
                    path = page.Path + "/" + ds["local:".Length..].Trim('/');
                else if (Guid.TryParse(ds, out var id) && byId.TryGetValue(id, out var dsItem))
                    path = dsItem.Path;
                else if (ds.StartsWith("/", StringComparison.Ordinal))
                    path = ds;

                if (path is not null && path.StartsWith(page.Path + "/", StringComparison.OrdinalIgnoreCase))
                    _inlineDatasources[path] = page.Path;
            }
        }
    }

    private static readonly Regex AnchorMediaHref = new(
        @"<a\b[^>]*?\bhref\s*=\s*(?<q>[""'])(?<url>(?:[^""']*/)?[-~]/media/[^""']*)\k<q>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// pageMediaLink: the file the page links to (e.g. its "Download PDF brochure" button), as a DAM
    /// reference ("graph://cmp/&lt;type&gt;/&lt;assetId&gt;", shown as Media in the CMS link editor).
    /// Looks at the components on the page layout in page order, then the page's own fields, and takes
    /// the first &lt;a href&gt; to a Sitecore media item. The file is put in the DAM first if needed.
    /// </summary>
    private async Task<string?> FindPageMediaLinkAsync(
        SitecoreItemDto page,
        MigrationOptions options,
        IdMapStore idMap,
        List<string>? notes,
        CancellationToken cancellationToken)
    {
        if (!options.UseDam || _dam is null)
        {
            notes?.Add("link: DAM is off, no media link set.");
            return null;
        }

        page = await GetFullItemAsync(page, cancellationToken);
        var sources = new List<SitecoreItemDto>();
        var seen = new HashSet<Guid>();
        foreach (var rendering in SitecoreLayout.GetRenderings(FieldRaw(page, "__Renderings"), FieldRaw(page, "__Final Renderings")))
        {
            if (rendering.Datasource is null)
                continue;
            var ds = await ResolveDatasourceAsync(page, rendering.Datasource, cancellationToken);
            if (ds is not null && seen.Add(ds.Id))
                sources.Add(await GetFullItemAsync(ds, cancellationToken));
        }
        sources.Add(page);

        Guid? mediaId = null;
        foreach (var source in sources)
        {
            foreach (var field in source.Fields.Values.Where(f => !f.Name.StartsWith("__", StringComparison.Ordinal)))
            {
                foreach (Match m in AnchorMediaHref.Matches(field.Value ?? ""))
                {
                    var (id, path) = RichTextMediaLinks.Parse(System.Net.WebUtility.HtmlDecode(m.Groups["url"].Value));
                    mediaId = id ?? (path is null ? null : await ResolveMediaIdByPathAsync(path, cancellationToken));
                    if (mediaId is not null)
                        break;
                }
                if (mediaId is not null)
                    break;
            }
            if (mediaId is not null)
                break;
        }

        if (mediaId is null)
        {
            notes?.Add("link: no media link found on the page.");
            return null;
        }

        var mediaItem = await CachedItemByIdAsync(mediaId.Value, cancellationToken);
        var mediaPath = mediaItem?.Path ?? $"(media:{mediaId})";

        DamAssetEntry? entry = idMap.GetDamAsset(mediaId.Value);
        if (options.DryRun)
        {
            if (entry is null && _damGuidFieldId is not null)
            {
                var found = (await FindInDamByGuidAsync(mediaId.Value, cancellationToken)).FirstOrDefault();
                if (found is not null)
                {
                    notes?.Add($"link → DAM file {mediaPath}.");
                    return DamReference.For(found.Type, found.Id);
                }
            }

            notes?.Add(entry is null ? $"link → {mediaPath} (would be uploaded to the DAM first)." : $"link → DAM file {mediaPath}.");
            return entry is null ? null : DamReference.For(entry.AssetType, entry.AssetId);
        }

        var outcome = await EnsureDamAssetAsync(mediaId.Value, mediaPath, mediaItem?.DisplayName, options, idMap, cancellationToken);
        if (outcome is null)
        {
            notes?.Add($"link: {mediaPath} has no file in Sitecore, no media link set.");
            return null;
        }

        notes?.Add($"link → DAM file {mediaPath}{(outcome.Uploaded ? " (uploaded)" : "")}.");
        return DamReference.For(outcome.Entry.AssetType, outcome.Entry.AssetId);
    }

    private async Task<SitecoreItemDto?> ResolveDatasourceAsync(SitecoreItemDto page, string datasource, CancellationToken cancellationToken)
    {
        var ds = datasource.Trim();
        if (ds.StartsWith("query:", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Guid.TryParse(ds, out var id))
            return await CachedItemByIdAsync(id, cancellationToken);

        var path = ds.StartsWith("local:", StringComparison.OrdinalIgnoreCase)
            ? page.Path + "/" + ds["local:".Length..].Trim('/')
            : ds.StartsWith("/", StringComparison.Ordinal) ? ds : page.Path + "/" + ds.Trim('/');
        return await CachedItemByPathAsync(path, cancellationToken);
    }

    // Sitecore items looked up while building fields (media, links, datasources) are cached for the run:
    // the same media item or datasource is often referenced by many items and by Pass B and Pass C.
    private readonly Dictionary<Guid, SitecoreItemDto?> _itemsById = new();
    private readonly Dictionary<string, SitecoreItemDto?> _itemsByPath = new(StringComparer.OrdinalIgnoreCase);

    private async Task<SitecoreItemDto?> CachedItemByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        if (_itemsById.TryGetValue(id, out var cached))
            return cached;
        var item = await _sitecore.GetItemByIdAsync(id, cancellationToken);
        _itemsById[id] = item;
        return item;
    }

    private async Task<SitecoreItemDto?> CachedItemByPathAsync(string path, CancellationToken cancellationToken)
    {
        if (_itemsByPath.TryGetValue(path, out var cached))
            return cached;
        var item = await _sitecore.GetItemByPathAsync(path, cancellationToken);
        _itemsByPath[path] = item;
        return item;
    }

    private async Task<SitecoreItemDto> GetFullItemAsync(SitecoreItemDto item, CancellationToken cancellationToken)
    {
        if (_fullItems.TryGetValue(item.Id, out var cached))
            return cached;

        var full = await _sitecore.GetItemByIdAsync(item.Id, cancellationToken) ?? item;
        if (_fallbackLanguage is { } fallback && !HasLanguageVersion(full))
        {
            // Main pass of an 'All languages' run in another language (th-TH master): the item has no version in it,
            // so it is read in the fallback language (en) and still created in the main language, which stays master.
            _sitecore.UseLanguage(fallback);
            try
            {
                if (await _sitecore.GetItemByIdAsync(item.Id, cancellationToken) is { } other && HasLanguageVersion(other))
                {
                    full = other;
                    _filledFromFallback.Add(item.Id);
                }
            }
            finally
            {
                _sitecore.UseLanguage(_fallbackMain!);
            }
        }
        _fullItems[item.Id] = full;
        return full;
    }

    /// <summary>The fallback language and the main Sitecore language during the main pass of an 'All languages'
    /// run whose main language is not English; null otherwise.</summary>
    private string? _fallbackLanguage;
    private string? _fallbackMain;
    private readonly HashSet<Guid> _filledFromFallback = [];
    private const string FallbackLanguage = "en";

    private async Task<Guid?> ResolveMediaIdByPathAsync(string path, CancellationToken cancellationToken)
    {
        if (_mediaIdsByPath.TryGetValue(path, out var known))
            return known;

        Guid? id = null;
        try
        {
            id = (await CachedItemByPathAsync(path, cancellationToken))?.Id;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not resolve media path {Path}", path);
        }

        _mediaIdsByPath[path] = id;
        return id;
    }

    private static string? FieldRaw(SitecoreItemDto item, string name)
    {
        var field = item.Fields.TryGetValue(name, out var f)
            ? f
            : item.Fields.Values.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        return field is null ? null : (string.IsNullOrEmpty(field.RawValue) ? field.Value : field.RawValue);
    }

    private string ResolveContainerKey(
        SitecoreItemDto item,
        IReadOnlyDictionary<Guid, SitecoreItemDto> byId,
        IdMapStore idMap,
        MappingIndex index,
        string rootContainerKey)
    {
        // Walk up path via parent: find nearest already-migrated ancestor.
        // Sitecore Item Service doesn't always give ParentId; use path prefix match.
        var candidates = byId.Values
            .Where(p => item.Path.StartsWith(p.Path + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Path.Length);

        foreach (var parent in candidates)
        {
            // 'Data blocks into page folders': the page's data folder stands for its Shared Blocks folder.
            if (_pageFolders.TryGetValue(parent.Path, out var pageFolderKey) && !string.IsNullOrEmpty(pageFolderKey))
                return pageFolderKey;
            // Blocks cannot hold child items: skip ancestors migrated as components.
            if (string.Equals(index.Find(parent)?.CreateAs, "component", StringComparison.OrdinalIgnoreCase))
                continue;
            var key = idMap.GetOptimizelyKey(parent.Id);
            if (!string.IsNullOrEmpty(key))
                return key;
        }

        return rootContainerKey;
    }

    /// <summary>DAM references checked against the DAM in this run (media id → reference, null when none).</summary>
    private readonly Dictionary<Guid, string?> _damChecked = new();

    /// <summary>What Pass B saved per CMS key in this run, so Pass C only saves items whose references changed.</summary>
    private readonly Dictionary<string, string> _savedFingerprints = new(StringComparer.OrdinalIgnoreCase);

    private static string Fingerprint(Dictionary<string, object?> properties) =>
        System.Text.Json.JsonSerializer.Serialize(properties);

    private readonly Dictionary<string, IReadOnlyList<OptimizelyChildItem>> _containerChildren = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Key of an item that already exists in the target container with the same content type and the same
    /// display name (or URL segment) and that no other Sitecore item is mapped to. Null when there is none.
    /// </summary>
    private async Task<string?> FindExistingInContainerAsync(
        SitecoreItemDto item,
        TypeMapping typeMap,
        IReadOnlyDictionary<Guid, SitecoreItemDto> byId,
        MappingIndex index,
        IdMapStore idMap,
        MigrationOptions options,
        CancellationToken cancellationToken,
        string? containerOverride = null)
    {
        var container = containerOverride ?? (string.IsNullOrWhiteSpace(typeMap.TargetContainerKey)
            ? ResolveContainerKey(item, byId, idMap, index, options.Paths.OptimizelyTargetContainerKey)
            : typeMap.TargetContainerKey.Trim());
        if (string.IsNullOrWhiteSpace(container))
            return null;

        if (!_containerChildren.TryGetValue(container, out var children))
        {
            try
            {
                children = await _optimizely.GetChildrenAsync(container, options.Optimizely.Locale, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warning(ex, "Could not list items in container {Container}; existing items are not checked", container);
                children = [];
            }
            _containerChildren[container] = children;
        }

        var displayName = (string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName).Trim();
        var segment = item.Name.Trim().Replace(' ', '-');
        return children
            .Where(c => string.Equals(c.ContentType, typeMap.OptimizelyContentType, StringComparison.OrdinalIgnoreCase))
            .Where(c => string.Equals(c.DisplayName?.Trim(), displayName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(c.RouteSegment, segment, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Key)
            .FirstOrDefault(key => !idMap.IsOptimizelyKeyMapped(key));
    }

    /// <summary>
    /// Before saving anything: compares the mappings this run uses with the CMS content types, so a mapping that
    /// the CMS would reject (type or property missing, child block type not allowed) is reported up front instead
    /// of as many failed items. Warnings only; the run continues.
    /// </summary>
    private async Task CheckMappingAgainstCmsAsync(
        IReadOnlyList<SitecoreItemDto> items, MappingIndex index, MigrationRunResult result, CancellationToken cancellationToken)
    {
        var typeOf = items.ToDictionary(i => i.Id, i => index.Find(i));
        Task<OptimizelyTypeSchema?> SchemaAsync(string key) => CmsSchemaAsync(key, cancellationToken);

        var warnings = new HashSet<string>();
        foreach (var map in typeOf.Values.OfType<TypeMapping>().DistinctBy(m => m.SitecoreTemplateId))
        {
            if (string.IsNullOrWhiteSpace(map.OptimizelyContentType)
                || string.Equals(map.CreateAs, "folder", StringComparison.OrdinalIgnoreCase)
                || map.OptimizelyContentType.StartsWith("Sys", StringComparison.OrdinalIgnoreCase))
                continue;

            var schema = await SchemaAsync(map.OptimizelyContentType);
            if (schema is null)
                continue; // cannot read the type: nothing to compare
            if (!schema.Exists)
            {
                warnings.Add($"Mapping: {map.SitecoreTemplateName} maps to the CMS type {map.OptimizelyContentType}, which does not exist in the CMS.");
                continue;
            }

            foreach (var field in map.Fields ?? [])
            {
                if (string.IsNullOrWhiteSpace(field.Optimizely))
                    continue;
                if (!schema.Properties.TryGetValue(field.Optimizely, out var property))
                {
                    warnings.Add($"Mapping: {map.SitecoreTemplateName}.{field.Sitecore} goes to {map.OptimizelyContentType}.{field.Optimizely}, which the CMS type does not have; it will be left out.");
                    continue;
                }
                if (property.AllowedTypes.Count == 0
                    || field.Kind is not ("childComponents" or "childContent"))
                    continue;

                // Child items of this type that go into the property must be an allowed block type.
                var parents = items.Where(i => typeOf[i.Id] == map).Select(i => i.Path + "/").ToList();
                var childTypes = items
                    .Where(c => parents.Any(p => c.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase) && c.Path.IndexOf('/', p.Length) < 0))
                    .Select(c => typeOf[c.Id]?.OptimizelyContentType)
                    .OfType<string>()
                    .Where(t => !property.AllowedTypes.Contains(t, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (childTypes.Count > 0)
                    warnings.Add($"Mapping: {map.OptimizelyContentType}.{field.Optimizely} only allows {string.Join(", ", property.AllowedTypes)}, " +
                                 $"but child items of {map.SitecoreTemplateName} map to {string.Join(", ", childTypes)}; the CMS will reject them.");
            }
        }

        foreach (var warning in warnings.Order())
        {
            result.Warnings.Add(warning);
            _log.Warning("{Warning}", warning);
            Report("WARNING " + warning);
        }
    }

    /// <summary>Same name: item name or display name against the CMS display name or URL segment, ignoring case,
    /// spaces, dashes and punctuation.</summary>
    private static bool IsSameItem(SitecoreItemDto item, OptimizelyChildItem page)
    {
        static string N(string? v) => new((v ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var names = new[] { N(item.Name), N(item.DisplayName) }.Where(n => n.Length > 0).ToHashSet();
        return names.Contains(N(page.DisplayName)) || names.Contains(N(page.RouteSegment));
    }

    private async Task MapSourceItemToContainerAsync(
        IReadOnlyList<SitecoreItemDto> ordered,
        MigrationOptions options,
        MappingIndex index,
        IdMapStore idMap,
        CancellationToken cancellationToken)
    {
        var paths = options.Paths;
        if (!paths.SourceIsContainer || paths.SingleItemOnly || paths.FirstLevelChildrenOnly)
            return;

        var container = paths.OptimizelyTargetContainerKey?.Trim();
        if (string.IsNullOrEmpty(container))
            return;

        var sourcePath = paths.SitecoreSourcePath.TrimEnd('/');
        var root = ordered.FirstOrDefault(i => string.Equals(i.Path.TrimEnd('/'), sourcePath, StringComparison.OrdinalIgnoreCase));
        if (root is null)
            return;

        // The container can only BE the path item when it is the same kind of item. Otherwise (for example
        // a Page pointed at the Home page) the container is the parent: the path item is created inside it,
        // with its sub-items below it, as when the option is off.
        var mappedType = index.Find(root)?.OptimizelyContentType;
        var containerType = await _optimizely.GetContentTypeAsync(container, cancellationToken);
        if (!string.IsNullOrEmpty(mappedType) && !string.IsNullOrEmpty(containerType)
            && !string.Equals(mappedType, containerType, StringComparison.OrdinalIgnoreCase))
        {
            if (!options.DryRun && string.Equals(idMap.GetOptimizelyKey(root.Id), container, StringComparison.OrdinalIgnoreCase))
                idMap.Remove(root.Id);
            Report($"{root.Path} maps to {mappedType}, but the container {container} is a {containerType}, " +
                   $"so it is the parent: {root.Path} is created inside it with its sub-items below it.");
            return;
        }

        var previous = idMap.GetOptimizelyKey(root.Id);
        if (string.Equals(previous, container, StringComparison.OrdinalIgnoreCase))
            return;

        // The container already is the CMS page of another Sitecore item (for example About Ricoh's key given
        // with "Container is this page" while migrating Environment and sustainability): taking it over would
        // overwrite and rename that page. Use it as the parent instead.
        var owner = idMap.OtherItemMappedTo(container, root.Id);
        if (owner is not null)
        {
            Report($"{container} is already the CMS page of {owner}, so it is not used as {root.Path}; " +
                   $"{root.Path} goes inside it instead. Untick 'Container is this page' or give the key of the page for {root.Path}.");
            return;
        }

        // The container must be this item's page: same name. Otherwise (the page of another item that is not in
        // the ID map, for example one made by hand) it would be overwritten and renamed. Use it as the parent instead.
        var page = await _optimizely.GetItemAsync(container, options.Optimizely.Locale, cancellationToken);
        if (page is not null && (page.DisplayName is not null || page.RouteSegment is not null) && !IsSameItem(root, page))
        {
            Report($"{container} is the CMS page '{page.DisplayName ?? page.RouteSegment}', not {root.Path}, " +
                   $"so it is not used as its page; {root.Path} goes inside it instead.");
            return;
        }

        if (options.DryRun)
        {
            Report($"Dry-run: {root.Path} would use the container {container} as its page (not created again).");
            return;
        }

        idMap.Upsert(new IdMapEntry
        {
            SitecoreItemId = root.Id,
            OptimizelyKey = container,
            ContentType = containerType ?? mappedType ?? string.Empty,
            SourcePath = root.Path,
            TargetPath = paths.OptimizelyTargetPathLabel,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        Report(string.IsNullOrEmpty(previous)
            ? $"{root.Path} uses the container {container} as its page; sub-pages go directly in it."
            : $"{root.Path} now uses the container {container} as its page (was {previous}); sub-pages go directly in it.");
    }

    private static readonly Regex MissingReferencePattern =
        new(@"Referenced content '([^'\\]+)' does not exist", RegexOptions.Compiled);

    /// <summary>
    /// Saves, and if the CMS rejects references it does not know (for example a DAM image
    /// "cms://content/DamImageSource/… does not exist"), removes only those references and saves again,
    /// so the item is still created with its other content.
    /// </summary>
    /// <summary>How long to wait before sending a DAM image the CMS does not know yet (it was just uploaded
    /// and is still being indexed). Tests set it to zero.</summary>
    public TimeSpan DamIndexWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many times to wait for the CMS to know a new DAM image before leaving it out.</summary>
    public const int DamIndexTries = 4;

    private const string DamImagePrefix = "cms://content/DamImageSource/";

    private async Task<OptimizelyContentResult> SaveDroppingMissingReferencesAsync(
        Func<Task<OptimizelyContentResult>> save,
        Dictionary<string, object?> properties,
        List<string>? notes,
        string path,
        CancellationToken cancellationToken = default)
    {
        var waits = 0;
        var undefinedDropped = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await save();
            }
            catch (Exception ex) when (undefinedDropped < 50 && UndefinedProperty(ex.Message) is { } undefinedName
                                       && properties.Remove(undefinedName))
            {
                // The mapping names a property the CMS type does not have (any more): save the rest instead of
                // failing the whole item.
                undefinedDropped++;
                attempt--;
                // Remember it for the run, so later items of this type and Pass C do not send it again.
                if (UndefinedPropertyPattern.Match(ex.Message) is { Success: true } um && um.Groups[2].Success)
                {
                    if (!_undefinedByType.TryGetValue(um.Groups[2].Value, out var names))
                        _undefinedByType[um.Groups[2].Value] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    names.Add(undefinedName);
                }
                _log.Warning("CMS type has no property {Property} for {Path}; saving without it", undefinedName, path);
                notes?.Add($"Left out '{undefinedName}': the CMS content type does not have this property (update the mapping or the CMS type).");
            }
            catch (Exception ex) when (attempt < 3 + DamIndexTries && StaleReferenceProperty(ex.Message, properties) is { } staleProperty)
            {
                // "The 'Button' property references content that no longer exists": usually a DAM file (PDF) linked
                // a few seconds after it was uploaded. Wait for the CMS to know it, then leave the link out.
                if (waits < DamIndexTries && ContainsDamReference(properties[staleProperty]))
                {
                    waits++;
                    _log.Information("CMS does not know the DAM file in {Property} for {Path} yet; waiting {Seconds}s ({Try}/{Tries})",
                        staleProperty, path, DamIndexWait.TotalSeconds, waits, DamIndexTries);
                    if (DamIndexWait > TimeSpan.Zero)
                        await Task.Delay(DamIndexWait, cancellationToken);
                    continue;
                }

                // Emptied, not removed: an update keeps the CMS value of a property it does not send, which would
                // bring the stale link back.
                if (properties[staleProperty] is null)
                    throw;
                properties[staleProperty] = null;
                _log.Warning("CMS rejected the reference in {Property} for {Path}; saving without it", staleProperty, path);
                notes?.Add(waits > 0
                    ? $"Left out '{staleProperty}': the CMS still did not have the linked file after {waits} wait(s) of {DamIndexWait.TotalSeconds:0}s (re-run to fill it)."
                    : $"Left out '{staleProperty}': it links to content the CMS does not have.");
            }
            catch (Exception ex) when (attempt < 3 + DamIndexTries && MissingReferences(ex.Message) is { Count: > 0 } missing)
            {
                // A DAM image uploaded a few seconds ago is not known to the CMS until it is indexed:
                // when the image is in the DAM, wait and send it again before leaving it out.
                if (waits < DamIndexTries && await AllInDamAsync(missing, cancellationToken))
                {
                    waits++;
                    _log.Information("CMS does not know DAM image(s) {Refs} for {Path} yet; waiting {Seconds}s ({Try}/{Tries})",
                        string.Join(", ", missing), path, DamIndexWait.TotalSeconds, waits, DamIndexTries);
                    if (DamIndexWait > TimeSpan.Zero)
                        await Task.Delay(DamIndexWait, cancellationToken);
                    continue;
                }

                if (RemoveReferences(properties, missing) == 0)
                    throw;

                _log.Warning("CMS rejected missing references for {Path}: {Refs}; saving without them", path, string.Join(", ", missing));
                notes?.Add(waits > 0
                    ? $"Left out references the CMS still did not have after {waits} wait(s) of {DamIndexWait.TotalSeconds:0}s: {string.Join(", ", missing)}."
                    : $"Left out references the CMS does not have: {string.Join(", ", missing)}.");
            }
        }
    }

    private static readonly Regex UndefinedPropertyPattern =
        new(@"Property '([^']+)' is not defined on content type(?: '([^']+)')?", RegexOptions.IgnoreCase);

    /// <summary>Properties the CMS said a content type does not have, per type, for this run.</summary>
    private readonly Dictionary<string, HashSet<string>> _undefinedByType = new(StringComparer.OrdinalIgnoreCase);

    private static string? UndefinedProperty(string message) =>
        UndefinedPropertyPattern.Match(message) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>True when every reference is a DAM image that exists in the DAM.</summary>
    private async Task<bool> AllInDamAsync(ISet<string> refs, CancellationToken cancellationToken)
    {
        if (_dam is null || refs.Count == 0)
            return false;
        foreach (var r in refs)
        {
            if (!r.StartsWith(DamImagePrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                if (await _dam.GetAssetAsync(r[DamImagePrefix.Length..], "image", cancellationToken) is null)
                    return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warning(ex, "Could not check DAM image {Ref}", r);
                return false;
            }
        }
        return true;
    }

    private static readonly Regex StaleReferencePattern =
        new(@"property references content that no longer exists", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ErrorFieldPattern =
        new(@"""field""\s*:\s*""(?:initialVersion\.)?properties\.([A-Za-z0-9_]+)""", RegexOptions.Compiled);

    /// <summary>The property named in a "references content that no longer exists" error, when we sent it.</summary>
    public static string? StaleReferenceProperty(string? message, IDictionary<string, object?> properties)
    {
        if (string.IsNullOrEmpty(message) || !StaleReferencePattern.IsMatch(message))
            return null;
        foreach (Match m in ErrorFieldPattern.Matches(message))
        {
            var name = properties.Keys.FirstOrDefault(k => string.Equals(k, m.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
            if (name is not null)
                return name;
        }
        return null;
    }

    private static bool ContainsDamReference(object? value) => value switch
    {
        string s => s.Contains("cms://content/Dam", StringComparison.OrdinalIgnoreCase) || s.StartsWith("graph://cmp", StringComparison.OrdinalIgnoreCase),
        IDictionary<string, object?> d => d.Values.Any(ContainsDamReference),
        System.Collections.IEnumerable e => e.Cast<object?>().Any(ContainsDamReference),
        _ => false
    };

    internal static HashSet<string> MissingReferences(string? message)
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(message))
            return refs;
        foreach (Match m in MissingReferencePattern.Matches(message))
            refs.Add(m.Groups[1].Value);
        return refs;
    }

    /// <summary>Removes the given references anywhere in the property tree. Returns how many were removed.</summary>
    internal static int RemoveReferences(object? node, ISet<string> refs)
    {
        var removed = 0;
        switch (node)
        {
            case IDictionary<string, object?> dict:
                foreach (var key in dict.Keys.ToList())
                {
                    var value = dict[key];
                    if (value is string s && refs.Contains(s))
                    {
                        dict[key] = null;
                        removed++;
                    }
                    else
                    {
                        removed += RemoveReferences(value, refs);
                    }
                }
                break;

            case System.Collections.IList list when !list.IsReadOnly && !list.IsFixedSize:
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    var element = list[i];
                    var isMissing = element is string s && refs.Contains(s)
                                    || element is IDictionary<string, object?> d && d.Count == 1
                                       && d.TryGetValue("reference", out var r) && r is string rs && refs.Contains(rs);
                    if (isMissing)
                    {
                        list.RemoveAt(i);
                        removed++;
                    }
                    else
                    {
                        removed += RemoveReferences(element, refs);
                    }
                }
                break;
        }
        return removed;
    }

    private static bool IsMissingOptimizelyContent(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        return msg.Contains("Update content failed (403)", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("Update content failed (404)", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("Unable to access content item", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("Unable to find content item", StringComparison.OrdinalIgnoreCase)
               // Deleted in the CMS (in the trash): 400 "… has been deleted and can therefore not be modified."
               || msg.Contains("has been deleted", StringComparison.OrdinalIgnoreCase);
    }

    private static MigrationItemResult Fail(SitecoreItemDto item, string? contentType, string message) =>
        new()
        {
            SitecoreId = item.Id,
            SitecorePath = item.Path,
            TemplateName = item.TemplateName,
            OptimizelyContentType = contentType,
            Status = MigrationItemStatus.Failed,
            Message = message
        };

    private async Task<IReadOnlyList<SitecoreItemDto>> ExcludeSkippedItemsAsync(
        IReadOnlyList<SitecoreItemDto> items,
        IReadOnlySet<Guid> roots,
        MigrationRunResult result,
        CancellationToken cancellationToken)
    {
        _skipIds.Clear();
        _skipPaths.Clear();
        if (roots.Count == 0)
            return items;

        _skipIds.UnionWith(roots);
        var loaded = items.ToDictionary(i => i.Id);
        foreach (var id in roots)
        {
            var item = loaded.TryGetValue(id, out var loadedItem)
                ? loadedItem
                : await CachedItemByIdAsync(id, cancellationToken);
            if (item is null)
            {
                Report($"Skip GUID {id:D} was not found in Sitecore.");
                continue;
            }

            _skipPaths.Add(item.Path);
        }

        var kept = new List<SitecoreItemDto>(items.Count);
        var skippedCount = 0;
        foreach (var item in items)
        {
            if (!IsUnderSkipPath(item))
            {
                kept.Add(item);
                continue;
            }

            _skipIds.Add(item.Id);
            skippedCount++;
            var listed = roots.Contains(item.Id);
            var skipped = new MigrationItemResult
            {
                SitecoreId = item.Id,
                SitecorePath = item.Path,
                TemplateName = item.TemplateName,
                Status = MigrationItemStatus.Skipped,
                Message = listed
                    ? "Skipped: this Sitecore item is in the skip list."
                    : "Skipped: a parent item is in the skip list."
            };
            result.Items.Add(skipped);
            Report(skipped.Message + " " + item.Path, item: skipped);
        }

        Report($"Skip list: {roots.Count} GUID(s), {skippedCount} item(s) left out.");
        return kept;
    }

    private bool IsSkipped(SitecoreItemDto item) =>
        _skipIds.Contains(item.Id) || IsUnderSkipPath(item);

    private bool IsUnderSkipPath(SitecoreItemDto item)
    {
        foreach (var path in _skipPaths)
        {
            if (item.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                item.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private void Report(string message, int current = 0, int total = 0, MigrationItemResult? item = null)
    {
        // A language pass shows only its own rows ([locale]) and failures, not the main pass's skips again.
        if (item is not null && !KeepLanguageRow(item))
            item = null;
        _log.Information("{Message}", message);
        Progress?.Invoke(this, new MigrationProgressEventArgs
        {
            Message = message,
            Current = current,
            Total = total,
            Item = item
        });
    }
}
