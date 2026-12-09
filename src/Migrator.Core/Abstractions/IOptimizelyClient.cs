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

public interface IOptimizelyClient
{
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
