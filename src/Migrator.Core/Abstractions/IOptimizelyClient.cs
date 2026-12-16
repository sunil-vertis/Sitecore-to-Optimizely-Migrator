using Migrator.Core.Models;

namespace Migrator.Core.Abstractions;

public sealed class OptimizelyCreateContentRequest
{
    public string? Key { get; set; }
    public required string ContentType { get; set; }
    public required string Container { get; set; }
    public required string DisplayName { get; set; }
    public required string Locale { get; set; }
    public Dictionary<string, object?> Properties { get; set; } = new();

    /// <summary>
    /// System folders (e.g. SysContentFolder) do not support locale branches.
    /// When true, create omits locale from initialVersion.
    /// </summary>
    public bool IsFolder { get; set; }
}

public sealed class OptimizelyContentResult
{
    public required string Key { get; set; }
    public string? ContentType { get; set; }
    public string? DisplayName { get; set; }
}

public sealed class OptimizelyMediaUploadResult
{
    public required string Key { get; set; }
    public string? Url { get; set; }
}

/// <summary>An item that already exists directly inside a CMS container.</summary>
public sealed class OptimizelyChildItem
{
    public required string Key { get; init; }
    public string? ContentType { get; init; }
    public string? DisplayName { get; init; }
    public string? RouteSegment { get; init; }
}

/// <summary>A CMS content type as far as the migrator needs it: does it exist, and its properties.</summary>
public sealed class OptimizelyTypeSchema
{
    public required string Key { get; init; }
    public bool Exists { get; init; } = true;
    public Dictionary<string, OptimizelyPropertySchema> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class OptimizelyPropertySchema
{
    public string? Type { get; init; }
    /// <summary>Content types allowed in the property (for an array: in its items). Empty = any.</summary>
    public List<string> AllowedTypes { get; init; } = [];
    /// <summary>For an array: the type of its items ("content" = any block with its own contentType,
    /// "component" = one fixed block type).</summary>
    public string? ItemType { get; init; }
    /// <summary>For an array of "component": the one block type its items must be (items.contentType), when set.</summary>
    public string? ItemContentType { get; init; }
    /// <summary>Dropdown (selectOne) options of the property; empty when it is not a dropdown.</summary>
    public List<string> Choices { get; init; } = [];
    /// <summary>True when the property has its own value per language; otherwise one value is shared by all languages.</summary>
    public bool IsLocalized { get; init; }
}

public interface IOptimizelyClient
{
    /// <summary>
    /// Publishes the latest version of the item in <paramref name="locale"/>.
    /// Returns false when there is nothing to publish (already published, or no version in that locale).
    /// </summary>
    Task<bool> PublishAsync(string contentKey, string locale, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>The content type definition, or null when it cannot be read (then nothing is checked).</summary>
    Task<OptimizelyTypeSchema?> GetContentTypeSchemaAsync(string typeKey, CancellationToken cancellationToken = default) =>
        Task.FromResult<OptimizelyTypeSchema?>(null);

    /// <summary>Key, type and names of one item (latest version in the locale), or null when it is unknown.</summary>
    Task<OptimizelyChildItem?> GetItemAsync(string contentKey, string locale, CancellationToken cancellationToken = default) =>
        Task.FromResult<OptimizelyChildItem?>(null);

    /// <summary>Key of the item's parent (container), or null when it is unknown.</summary>
    Task<string?> GetContainerAsync(string contentKey, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <summary>Moves the item under another parent (container).</summary>
    Task MoveAsync(string contentKey, string containerKey, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>Content type key of the item, or null when it is unknown (not found or not supported).</summary>
    Task<string?> GetContentTypeAsync(string contentKey, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <summary>False when the item was deleted from the CMS (or never existed).</summary>
    Task<bool> ContentExistsAsync(string contentKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    /// <summary>
    /// Items directly inside <paramref name="containerKey"/>, with display name and route segment in
    /// <paramref name="locale"/> where the item has one. Used to avoid creating an item that already exists.
    /// </summary>
    Task<IReadOnlyList<OptimizelyChildItem>> GetChildrenAsync(
        string containerKey,
        string locale,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OptimizelyChildItem>>([]);

    /// <summary>Keys of the languages (locales) enabled in the CMS, e.g. "en", "th-TH". Empty when unknown.</summary>
    Task<IReadOnlyList<string>> GetEnabledLocalesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Saves the item's version in another language (<paramref name="locale"/>) next to the versions it already has.
    /// Only <paramref name="properties"/> (the localized ones) are sent; values shared by all languages are left alone.
    /// </summary>
    Task<OptimizelyContentResult> UpdateLanguageVersionAsync(
        string contentKey,
        string locale,
        string displayName,
        Dictionary<string, object?> properties,
        CancellationToken cancellationToken = default) =>
        UpdateContentAsync(contentKey, locale, displayName, properties, cancellationToken);

    Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default);

    Task<OptimizelyContentResult> CreateContentAsync(
        OptimizelyCreateContentRequest request,
        CancellationToken cancellationToken = default);

    Task<OptimizelyContentResult> UpdateContentAsync(
        string contentKey,
        string locale,
        string displayName,
        Dictionary<string, object?> properties,
        CancellationToken cancellationToken = default);

    Task<OptimizelyMediaUploadResult> UploadMediaAsync(
        string fileName,
        string contentType,
        byte[] data,
        string containerKey,
        CancellationToken cancellationToken = default);
}
