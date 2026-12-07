namespace Migrator.Core.Abstractions;

public sealed class DamAssetResult
{
    public required string Id { get; init; }

    public required string Type { get; init; }

    public string? Url { get; init; }

    /// <summary>Library folder the asset is in (null = library root or unknown).</summary>
    public string? FolderId { get; init; }

    public string? Title { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public bool IsArchived { get; init; }
}

public sealed class DamFolder
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? ParentFolderId { get; init; }

    public string? Path { get; init; }
}

/// <summary>A DAM API call that returned a non-success status code.</summary>
public sealed class DamApiException : InvalidOperationException
{
    public DamApiException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public int StatusCode { get; }

    public bool IsNotFound => StatusCode == 404;
}

public interface IDamClient
{
    Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> ResolveFieldIdsAsync(
        IEnumerable<string> fieldNames,
        CancellationToken cancellationToken = default);

    Task<DamAssetResult> UploadAssetAsync(
        string fileName,
        string contentType,
        byte[] data,
        string title,
        string? folderId,
        CancellationToken cancellationToken = default);

    Task SetTextFieldsAsync(
        string assetId,
        IReadOnlyDictionary<string, string> valuesByFieldId,
        CancellationToken cancellationToken = default);

    /// <summary>The asset as the DAM has it now, or null when it no longer exists (deleted).</summary>
    Task<DamAssetResult?> GetAssetAsync(
        string assetId,
        string assetType,
        CancellationToken cancellationToken = default);

    /// <summary>Current values of the asset's fields, by field id (first value only).</summary>
    Task<IReadOnlyDictionary<string, string?>> GetFieldValuesAsync(
        string assetId,
        CancellationToken cancellationToken = default);

    /// <summary>Assets whose field <paramref name="fieldId"/> has the value <paramref name="value"/>.</summary>
    Task<IReadOnlyList<DamAssetResult>> FindAssetsByFieldAsync(
        string fieldId,
        string value,
        CancellationToken cancellationToken = default);

    /// <summary>Direct subfolders of <paramref name="parentFolderId"/> (null = library root).</summary>
    Task<IReadOnlyList<DamFolder>> GetChildFoldersAsync(
        string? parentFolderId,
        CancellationToken cancellationToken = default);

    Task<DamFolder> CreateFolderAsync(
        string name,
        string? parentFolderId,
        CancellationToken cancellationToken = default);

    /// <summary>Moves an asset into a library folder.</summary>
    Task MoveAssetAsync(
        string assetId,
        string assetType,
        string folderId,
        CancellationToken cancellationToken = default);
}
