using Migrator.Core.Models;

namespace Migrator.Core.Transforms;

public sealed class FieldTransformContext
{
    public required SitecoreItemDto Item { get; init; }
    public required FieldMapping FieldMapping { get; init; }
    public required Func<Guid, string?> ResolveOptimizelyKey { get; init; }
    public required Func<Guid, Task<string?>> ResolveOrUploadMediaAsync { get; init; }

    /// <summary>Public DAM URL for a Sitecore media item, when it was migrated to the DAM.</summary>
    public Func<Guid, string?>? ResolveMediaUrl { get; init; }

    /// <summary>Rewrite Sitecore media links in rich text to DAM URLs (media goes to the DAM).</summary>
    public bool RewriteRichTextMediaLinks { get; init; }

    /// <summary>Sitecore media item id for a media library path (e.g. "/sitecore/media library/Files/x"), or null.</summary>
    public Func<string, Task<Guid?>>? ResolveMediaIdByPathAsync { get; init; }

    /// <summary>Loads a Sitecore item by id. Used to read the lookup item behind a droplink.</summary>
    public Func<Guid, Task<SitecoreItemDto?>>? ResolveItemAsync { get; init; }

    /// <summary>Loads a Sitecore item by path, for example the site home item.</summary>
    public Func<string, Task<SitecoreItemDto?>>? ResolveItemByPathAsync { get; init; }
}

public interface IFieldTransformer
{
    string Kind { get; }

    Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default);
}
