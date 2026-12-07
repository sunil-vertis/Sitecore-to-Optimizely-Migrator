using Migrator.Core.Abstractions;

namespace Migrator.Core.Migration;

/// <summary>
/// Mirrors the Sitecore media library folder tree in the DAM, under a root folder.
/// "/sitecore/media library/RA/Files/PDFs/Brochure" goes into "&lt;root&gt;/RA/Files/PDFs".
/// Existing folders are reused (name match ignores case and outer spaces); a folder is created
/// only when the parent has no folder with that name, and each folder is created once per run.
/// </summary>
public sealed class DamFolderResolver
{
    public const string MediaLibraryRoot = "/sitecore/media library";

    private readonly IDamClient _dam;
    private readonly string? _rootFolderId;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Folder id by normalized relative path ("" = root), and child folders by parent id.
    private readonly Dictionary<string, string?> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DamFolder>> _children = new(StringComparer.Ordinal);

    public DamFolderResolver(IDamClient dam, string? rootFolderId)
    {
        _dam = dam;
        _rootFolderId = string.IsNullOrWhiteSpace(rootFolderId) ? null : rootFolderId.Trim();
        _byPath[""] = _rootFolderId;
    }

    /// <summary>Folders created during this run (for reporting).</summary>
    public int CreatedCount { get; private set; }

    /// <summary>
    /// The folder names between the media library root and the item, e.g.
    /// "/sitecore/media library/RA/Files/PDFs/Brochure" → ["RA", "Files", "PDFs"].
    /// Paths outside the media library give no folders (asset goes into the root folder).
    /// </summary>
    public static IReadOnlyList<string> FolderSegmentsFor(string? sitecoreItemPath)
    {
        if (string.IsNullOrWhiteSpace(sitecoreItemPath))
            return [];

        var path = sitecoreItemPath.Trim().Replace('\\', '/');
        if (!path.StartsWith(MediaLibraryRoot + "/", StringComparison.OrdinalIgnoreCase))
            return [];

        var parts = path[(MediaLibraryRoot.Length + 1)..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();

        // The last part is the media item itself.
        return parts.Count <= 1 ? [] : parts.Take(parts.Count - 1).ToList();
    }

    /// <summary>Display path of the target folder, relative to the root folder ("" = root).</summary>
    public static string DisplayPathFor(string? sitecoreItemPath) =>
        string.Join("/", FolderSegmentsFor(sitecoreItemPath));

    /// <summary>Returns the DAM folder id for the item's Sitecore folder, creating missing folders.</summary>
    public async Task<string?> EnsureFolderForItemAsync(string? sitecoreItemPath, CancellationToken cancellationToken = default)
    {
        var segments = FolderSegmentsFor(sitecoreItemPath);
        if (segments.Count == 0)
            return _rootFolderId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var parent = _rootFolderId;
            var key = "";
            foreach (var segment in segments)
            {
                key = key + "/" + Normalize(segment);
                if (_byPath.TryGetValue(key, out var known))
                {
                    parent = known;
                    continue;
                }

                var children = await GetChildrenAsync(parent, cancellationToken);
                var match = children.FirstOrDefault(c => Normalize(c.Name) == Normalize(segment));
                if (match is null)
                {
                    match = await _dam.CreateFolderAsync(segment, parent, cancellationToken);
                    children.Add(match);
                    CreatedCount++;
                }

                _byPath[key] = match.Id;
                parent = match.Id;
            }

            return parent;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<DamFolder>> GetChildrenAsync(string? parentId, CancellationToken cancellationToken)
    {
        var cacheKey = parentId ?? "";
        if (!_children.TryGetValue(cacheKey, out var list))
        {
            list = (await _dam.GetChildFoldersAsync(parentId, cancellationToken)).ToList();
            _children[cacheKey] = list;
        }

        return list;
    }

    private static string Normalize(string name) => name.Trim().ToUpperInvariant();
}
