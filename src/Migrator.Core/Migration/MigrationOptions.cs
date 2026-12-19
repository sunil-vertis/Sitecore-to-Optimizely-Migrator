using Migrator.Core.Models;

namespace Migrator.Core.Migration;

public sealed class MigrationOptions
{
    public required SitecoreConnectionSettings Sitecore { get; init; }
    public required OptimizelyConnectionSettings Optimizely { get; init; }
    public required PathSettings Paths { get; init; }
    public required MappingConfig Mapping { get; init; }
    public required string IdMapDatabasePath { get; init; }
    public bool DryRun { get; init; } = true;
    public bool ContinueOnError { get; init; } = true;

    /// <summary>
    /// When false, items already in the id map are left unchanged and the run continues.
    /// When true, those items are updated.
    /// </summary>
    public bool OverwriteExisting { get; init; }
    public int MaxItems { get; init; } = 0; // 0 = unlimited

    /// <summary>
    /// When true, every page and block that was created or updated is published at the end of the run
    /// (after references are patched). Folders and DAM assets are not published.
    /// </summary>
    public bool PublishAfterSave { get; init; }

    /// <summary>
    /// When true, the run also migrates the item's other languages: every Sitecore language that is enabled in the
    /// CMS. The Sitecore language / Opti locale of the run (usually "en") goes first and creates the items; each other
    /// language then adds its version to the same CMS items, for the items that have a version in that language.
    /// </summary>
    public bool AllLanguages { get; init; }

    /// <summary>
    /// With <see cref="AllLanguages"/>: languages already migrated, left out of this run (CMS locale or Sitecore
    /// language code, e.g. th-TH, zh-Hant-HK or zh-HK). When the main language is skipped, the Sitecore items are
    /// still loaded but not migrated, and the other languages are added to the items already in the CMS.
    /// </summary>
    public IReadOnlySet<string> SkipLanguages { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads language codes separated by commas, semicolons, spaces or line breaks.</summary>
    public static HashSet<string> ParseLanguages(string? text) =>
        new((text ?? "").Split([',', ';', '\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When true, media goes to the Optimizely DAM first (with Sitecore Path and Sitecore GUID fields)
    /// and CMS content references the DAM asset. When false, media is uploaded as CMS media items.
    /// </summary>
    public bool UseDam { get; init; }

    /// <summary>Required when <see cref="UseDam"/> is true.</summary>
    public DamConnectionSettings? Dam { get; init; }

    /// <summary>
    /// Sitecore item ids to leave out of the run, together with every item under them.
    /// Empty means nothing is excluded.
    /// </summary>
    public IReadOnlySet<Guid> SkipItemIds { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Reads comma-separated Sitecore GUIDs. Spaces, semicolons, and line breaks are also separators.
    /// Blank text is an empty set. Braces around a GUID are optional.
    /// </summary>
    public static bool TryParseSkipItemIds(string? text, out HashSet<Guid> ids, out IReadOnlyList<string> invalid)
    {
        ids = [];
        var bad = new List<string>();
        invalid = bad;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        foreach (var token in text.Split([',', ';', '\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(token.Trim().Trim('{', '}'), out var id))
                ids.Add(id);
            else
                bad.Add(token.Trim());
        }

        return bad.Count == 0;
    }
}

public sealed class MigrationProgressEventArgs : EventArgs
{
    public required string Message { get; init; }
    public int Current { get; init; }
    public int Total { get; init; }
    public MigrationItemResult? Item { get; init; }
}
