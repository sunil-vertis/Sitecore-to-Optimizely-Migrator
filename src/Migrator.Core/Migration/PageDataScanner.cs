using Migrator.Core.Abstractions;
using Migrator.Core.Models;

namespace Migrator.Core.Migration;

/// <summary>One component item found inside a page's data folder.</summary>
public sealed record PageDataComponent(
    string Page,
    string Component,
    string TemplateName,
    Guid TemplateId,
    string TemplatePath,
    string OptimizelyType,
    Guid ItemId,
    string ItemPath);

/// <summary>One template used by components in page data folders, with how many components use it.</summary>
public sealed record PageDataTemplateSummary(
    string TemplateName,
    int Count,
    Guid TemplateId,
    string TemplatePath,
    string OptimizelyType,
    string ExamplePath);

public sealed class PageDataScanResult
{
    public List<PageDataComponent> Components { get; } = [];
    public int FolderCount { get; set; }

    public IReadOnlyList<PageDataTemplateSummary> Summary => Components
        .GroupBy(c => c.TemplateId)
        .Select(g => new PageDataTemplateSummary(
            g.First().TemplateName, g.Count(), g.Key, g.First().TemplatePath, g.First().OptimizelyType, g.First().ItemPath))
        .OrderByDescending(s => s.Count)
        .ThenBy(s => s.TemplateName, StringComparer.OrdinalIgnoreCase)
        .ToList();
}

/// <summary>
/// Read-only scan: walks the Sitecore tree under a root path, finds each page's data folder
/// (an item whose name or template name is <c>folderName</c>, e.g. "Page Data"), and lists every
/// item inside it with its template. Same output as the SPE "components in Page Data" script.
/// </summary>
public sealed class PageDataScanner(ISitecoreClient sitecore)
{
    public const string NotMapped = "(not mapped)";

    /// <summary>Lists only what is inside one data folder, given by its full Sitecore path.</summary>
    public async Task<PageDataScanResult> ScanFolderAsync(
        string folderPath,
        MappingConfig? mapping = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var folder = await sitecore.GetItemByPathAsync(folderPath.Trim(), cancellationToken)
                     ?? throw new InvalidOperationException($"Sitecore item not found: '{folderPath}'.");
        var result = new PageDataScanResult { FolderCount = 1 };
        progress?.Report($"Data folder: {folder.Path}");
        await CollectComponentsAsync(folder, result, BuildMappedTypes(mapping), new Dictionary<Guid, string>(), cancellationToken);
        return result;
    }

    /// <summary>
    /// Finds the data folder for the item at <paramref name="rootPath"/> and lists what is inside it.
    /// If the item is itself a data folder, only that folder is listed. Otherwise only the item's own
    /// data folder (a direct child) is listed, unless <paramref name="includeSubPages"/> is set, which
    /// also walks every page below it.
    /// </summary>
    public async Task<PageDataScanResult> ScanAsync(
        string rootPath,
        string folderName = "Page Data",
        MappingConfig? mapping = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        bool includeSubPages = false)
    {
        var result = new PageDataScanResult();
        var root = await sitecore.GetItemByPathAsync(rootPath.Trim(), cancellationToken)
                   ?? throw new InvalidOperationException($"Sitecore item not found: '{rootPath}'.");

        var mapped = BuildMappedTypes(mapping);
        var templatePaths = new Dictionary<Guid, string>();

        if (!includeSubPages)
        {
            var folders = IsDataFolder(root, folderName)
                ? [root]
                : (await sitecore.GetChildrenAsync(root.Id, cancellationToken)).Where(c => IsDataFolder(c, folderName)).ToList();
            foreach (var folder in folders)
            {
                result.FolderCount++;
                progress?.Report($"Data folder: {folder.Path}");
                await CollectComponentsAsync(folder, result, mapped, templatePaths, cancellationToken);
            }
            return result;
        }

        var queue = new Queue<SitecoreItemDto>();
        queue.Enqueue(root);
        var visited = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            if (IsDataFolder(current, folderName))
            {
                result.FolderCount++;
                progress?.Report($"Data folder {result.FolderCount}: {current.Path}");
                await CollectComponentsAsync(current, result, mapped, templatePaths, cancellationToken);
                continue; // its contents are components, not pages
            }

            visited++;
            if (visited % 25 == 0)
                progress?.Report($"Scanned {visited} items, {result.FolderCount} data folders, {result.Components.Count} components...");
            foreach (var child in await sitecore.GetChildrenAsync(current.Id, cancellationToken))
                queue.Enqueue(child);
        }

        return result;
    }

    private async Task CollectComponentsAsync(
        SitecoreItemDto folder,
        PageDataScanResult result,
        IReadOnlyDictionary<Guid, string> mapped,
        Dictionary<Guid, string> templatePaths,
        CancellationToken cancellationToken)
    {
        var page = ParentPath(folder.Path);
        var stack = new Stack<SitecoreItemDto>();
        foreach (var child in (await sitecore.GetChildrenAsync(folder.Id, cancellationToken)).Reverse())
            stack.Push(child);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = stack.Pop();
            result.Components.Add(new PageDataComponent(
                page,
                item.Name,
                item.TemplateName,
                item.TemplateId,
                await TemplatePathAsync(item.TemplateId, templatePaths, cancellationToken),
                mapped.TryGetValue(item.TemplateId, out var type) ? type : NotMapped,
                item.Id,
                item.Path));
            foreach (var child in (await sitecore.GetChildrenAsync(item.Id, cancellationToken)).Reverse())
                stack.Push(child);
        }
    }

    private async Task<string> TemplatePathAsync(Guid templateId, Dictionary<Guid, string> cache, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(templateId, out var path))
            return path;
        try
        {
            path = (await sitecore.GetItemByIdAsync(templateId, cancellationToken))?.Path ?? string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            path = string.Empty; // template items may not be readable with this API key; the name and ID still show
        }
        cache[templateId] = path;
        return path;
    }

    private static bool IsDataFolder(SitecoreItemDto item, string folderName) =>
        string.Equals(item.Name, folderName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(item.TemplateName, folderName, StringComparison.OrdinalIgnoreCase);

    private static string ParentPath(string path)
    {
        var i = path.TrimEnd('/').LastIndexOf('/');
        return i > 0 ? path[..i] : path;
    }

    private static Dictionary<Guid, string> BuildMappedTypes(MappingConfig? mapping)
    {
        var map = new Dictionary<Guid, string>();
        foreach (var t in mapping?.Types ?? [])
        {
            if (Guid.TryParse(t.SitecoreTemplateId?.Trim('{', '}', ' '), out var id) && !map.ContainsKey(id))
                map[id] = string.IsNullOrWhiteSpace(t.OptimizelyContentType) ? NotMapped : t.OptimizelyContentType;
        }
        return map;
    }
}
