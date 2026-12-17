using Migrator.Core.Abstractions;
using Migrator.Core.Models;

namespace Migrator.Tests;

/// <summary>In-memory DAM that behaves like the CMP API for the calls the migrator makes.</summary>
public sealed class FakeDam : IDamClient
{
    public const string PathFieldId = "field-path";
    public const string GuidFieldId = "field-guid";
    public const string RootFolderId = "root";

    public sealed class Asset
    {
        public required string Id { get; init; }
        public string Type { get; init; } = "raw_file";
        public string? FolderId { get; set; }
        public string Title { get; init; } = "";
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
        public bool Archived { get; init; }
        public Dictionary<string, string> Fields { get; } = new();
    }

    private int _next;
    public List<DamFolder> Folders { get; } = [new DamFolder { Id = RootFolderId, Name = "Sitecore Migration" }];
    public Dictionary<string, Asset> Assets { get; } = new();

    public int Uploads { get; private set; }
    public int FoldersCreated { get; private set; }
    public int Moves { get; private set; }
    public int FieldWrites { get; private set; }

    /// <summary>When true, the GUID search also returns assets whose value only contains the search text.</summary>
    public bool FuzzySearch { get; set; }

    /// <summary>Number of upcoming SetTextFieldsAsync calls that fail with a 500.</summary>
    public int FailNextFieldWrites { get; set; }

    public Asset AddAsset(Guid sitecoreId, string? folderId, string sitecorePath, string? guidText = null, DateTimeOffset? createdAt = null, bool archived = false)
    {
        var a = new Asset { Id = $"existing-{++_next}", FolderId = folderId, CreatedAt = createdAt ?? DateTimeOffset.UtcNow, Archived = archived };
        a.Fields[PathFieldId] = sitecorePath;
        a.Fields[GuidFieldId] = guidText ?? sitecoreId.ToString("B").ToUpperInvariant();
        Assets[a.Id] = a;
        return a;
    }

    public DamFolder AddFolder(string name, string? parentId)
    {
        var f = new DamFolder { Id = $"folder-{++_next}", Name = name, ParentFolderId = parentId };
        Folders.Add(f);
        return f;
    }

    /// <summary>Full folder path of a folder id, e.g. "Sitecore Migration/RA/Files".</summary>
    public string PathOf(string? folderId)
    {
        var parts = new List<string>();
        for (var f = Folders.FirstOrDefault(x => x.Id == folderId); f is not null; f = Folders.FirstOrDefault(x => x.Id == f.ParentFolderId))
            parts.Insert(0, f.Name);
        return string.Join("/", parts);
    }

    public List<Asset> AssetsWithGuid(Guid id) =>
        Assets.Values.Where(a => a.Fields.TryGetValue(GuidFieldId, out var g) && Guid.TryParse(g, out var x) && x == id).ToList();

    public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<IReadOnlyDictionary<string, string>> ResolveFieldIdsAsync(IEnumerable<string> fieldNames, CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Sitecore Path"] = PathFieldId,
            ["Sitecore GUID"] = GuidFieldId
        };
        return Task.FromResult<IReadOnlyDictionary<string, string>>(
            fieldNames.Where(map.ContainsKey).ToDictionary(n => n, n => map[n], StringComparer.OrdinalIgnoreCase));
    }

    public Task<DamAssetResult> UploadAssetAsync(string fileName, string contentType, byte[] data, string title, string? folderId, CancellationToken cancellationToken = default)
    {
        Uploads++;
        var type = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image"
            : contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video"
            : "raw_file";
        var a = new Asset { Id = $"asset-{++_next}", FolderId = folderId, Title = title, Type = type };
        Assets[a.Id] = a;
        return Task.FromResult(ToResult(a));
    }

    public Task SetTextFieldsAsync(string assetId, IReadOnlyDictionary<string, string> valuesByFieldId, CancellationToken cancellationToken = default)
    {
        var a = Get(assetId);
        if (FailNextFieldWrites > 0)
        {
            FailNextFieldWrites--;
            throw new DamApiException(500, "simulated field write failure");
        }

        FieldWrites++;
        foreach (var (k, v) in valuesByFieldId)
            a.Fields[k] = v;
        return Task.CompletedTask;
    }

    public Task<DamAssetResult?> GetAssetAsync(string assetId, string assetType, CancellationToken cancellationToken = default) =>
        Task.FromResult(Assets.TryGetValue(assetId, out var a) ? ToResult(a) : null);

    public Task<IReadOnlyDictionary<string, string?>> GetFieldValuesAsync(string assetId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string?>>(Get(assetId).Fields.ToDictionary(kv => kv.Key, kv => (string?)kv.Value));

    public Task<IReadOnlyList<DamAssetResult>> FindAssetsByFieldAsync(string fieldId, string value, CancellationToken cancellationToken = default)
    {
        var hits = Assets.Values.Where(a => a.Fields.TryGetValue(fieldId, out var v) &&
                                            (FuzzySearch ? v.Contains(value.Trim('{', '}')[..8], StringComparison.OrdinalIgnoreCase) : v == value));
        return Task.FromResult<IReadOnlyList<DamAssetResult>>(hits.Select(ToResult).ToList());
    }

    public Task<IReadOnlyList<DamFolder>> GetChildFoldersAsync(string? parentFolderId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DamFolder>>(Folders.Where(f => f.ParentFolderId == parentFolderId).ToList());

    public async Task<DamFolder> CreateFolderAsync(string name, string? parentFolderId, CancellationToken cancellationToken = default)
    {
        await Task.Yield(); // let concurrent callers interleave
        FoldersCreated++;
        return AddFolder(name, parentFolderId);
    }

    public Task MoveAssetAsync(string assetId, string assetType, string folderId, CancellationToken cancellationToken = default)
    {
        Get(assetId).FolderId = folderId;
        Moves++;
        return Task.CompletedTask;
    }

    private Asset Get(string id) =>
        Assets.TryGetValue(id, out var a) ? a : throw new DamApiException(404, $"asset {id} not found");

    private static DamAssetResult ToResult(Asset a) => new()
    {
        Id = a.Id,
        Type = a.Type,
        FolderId = a.FolderId,
        Url = $"https://dam.example/{a.Id}",
        Title = a.Title,
        CreatedAt = a.CreatedAt,
        IsArchived = a.Archived
    };
}

/// <summary>Sitecore with a fixed set of media items.</summary>
public sealed class FakeSitecore : ISitecoreClient
{
    public List<SitecoreItemDto> Items { get; } = [];
    public int Downloads { get; private set; }

    public SitecoreItemDto AddMedia(string path, Guid? id = null, string mimeType = "application/pdf")
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var item = new SitecoreItemDto(
            id ?? Guid.NewGuid(), path, name, name, Guid.NewGuid(), "Image", "en",
            new Dictionary<string, SitecoreFieldValue>(), [], IsMediaItem: true, MimeType: mimeType);
        Items.Add(item);
        return item;
    }

    public SitecoreItemDto AddItem(string path, string templateName, Guid templateId, Dictionary<string, string> fields)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var item = new SitecoreItemDto(
            Guid.NewGuid(), path, name, name, templateId, templateName, "en",
            fields.ToDictionary(kv => kv.Key, kv => new SitecoreFieldValue(kv.Key, "Rich Text", kv.Value, kv.Value)), []);
        Items.Add(item);
        return item;
    }

    public Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>The language items are read in ("en" = the fields given to AddItem).</summary>
    public string Language { get; private set; } = "en";
    public void UseLanguage(string language) => Language = language;

    /// <summary>Field values of an item in another language (item id, language) → fields. No entry = no version.</summary>
    public Dictionary<(Guid Id, string Language), Dictionary<string, string>> Versions { get; } = new();

    public void AddLanguages(params string[] languages)
    {
        if (!Items.Any(i => i.Path == "/sitecore/system/Languages"))
            AddItem("/sitecore/system/Languages", "Node", Guid.NewGuid(), new());
        foreach (var l in languages)
            AddItem("/sitecore/system/Languages/" + l, "Language", Guid.NewGuid(), new());
    }

    private SitecoreItemDto? InLanguage(SitecoreItemDto? item)
    {
        if (item is null || string.Equals(Language, "en", StringComparison.OrdinalIgnoreCase))
            return item;
        var has = Versions.TryGetValue((item.Id, Language), out var values);
        var fields = item.Fields.ToDictionary(kv => kv.Key, kv => has ? kv.Value : kv.Value with { Value = "", RawValue = "" });
        if (has)
            foreach (var (k, v) in values!)
                fields[k] = new SitecoreFieldValue(k, "Rich Text", v, v);
        fields["__Revision"] = new SitecoreFieldValue("__Revision", "Single-Line Text", has ? "rev" : "", has ? "rev" : "");
        fields["__Created"] = new SitecoreFieldValue("__Created", "Datetime", has ? "20261215T000000Z" : "", has ? "20261215T000000Z" : "");
        return item with { Language = Language, Fields = fields };
    }

    public Task<SitecoreItemDto?> GetItemByPathAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(InLanguage(Items.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))));

    public Task<SitecoreItemDto?> GetItemByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(InLanguage(Items.FirstOrDefault(i => i.Id == id)));

    public Task<IReadOnlyList<SitecoreItemDto>> GetChildrenAsync(Guid parentId, CancellationToken cancellationToken = default)
    {
        var parent = Items.FirstOrDefault(i => i.Id == parentId);
        return Task.FromResult<IReadOnlyList<SitecoreItemDto>>(parent is null ? [] : Items
            .Where(i => i.Path.StartsWith(parent.Path + "/", StringComparison.OrdinalIgnoreCase) && i.Path.LastIndexOf('/') == parent.Path.Length)
            .ToList());
    }

    public Task<IReadOnlyList<SitecoreItemDto>> GetSubtreeAsync(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null) =>
        Task.FromResult<IReadOnlyList<SitecoreItemDto>>(Items.Where(i => i.Path.StartsWith(path, StringComparison.OrdinalIgnoreCase)).ToList());

    public Task<SitecoreMediaBinary?> DownloadMediaAsync(Guid mediaItemId, CancellationToken cancellationToken = default)
    {
        Downloads++;
        var item = Items.First(i => i.Id == mediaItemId);
        var mime = string.IsNullOrWhiteSpace(item.MimeType) ? "application/pdf" : item.MimeType;
        var extension = mime.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg"
            : mime.Equals("image/png", StringComparison.OrdinalIgnoreCase) ? ".png"
            : ".pdf";
        return Task.FromResult<SitecoreMediaBinary?>(new SitecoreMediaBinary(mediaItemId, item.Name + extension, mime, [1, 2, 3]));
    }

    public Task<SitecoreFlattenedTemplate?> GetFlattenedTemplateAsync(Guid templateId, CancellationToken cancellationToken = default) =>
        Task.FromResult<SitecoreFlattenedTemplate?>(null);
}

/// <summary>CMS that records what the migrator sends.</summary>
public sealed class RecordingCms : IOptimizelyClient
{
    public List<OptimizelyCreateContentRequest> Created { get; } = [];
    public Dictionary<string, OptimizelyChildItem> Items { get; } = new();
    public Dictionary<string, OptimizelyTypeSchema> Schemas { get; } = new();

    public Task<OptimizelyTypeSchema?> GetContentTypeSchemaAsync(string typeKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(Schemas.TryGetValue(typeKey, out var t) ? t : null);

    public Task<OptimizelyChildItem?> GetItemAsync(string contentKey, string locale, CancellationToken cancellationToken = default) =>
        Task.FromResult(Items.TryGetValue(contentKey, out var i) ? i : null);

    /// <summary>Content type of existing CMS items (key → type).</summary>
    public Dictionary<string, string> ContentTypes { get; } = new();
    public Task<string?> GetContentTypeAsync(string contentKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(ContentTypes.TryGetValue(contentKey, out var t) ? t : null);
    public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>Languages enabled in the CMS.</summary>
    public List<string> EnabledLocales { get; } = ["en"];
    public Task<IReadOnlyList<string>> GetEnabledLocalesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(EnabledLocales);

    /// <summary>Language versions saved by a language pass.</summary>
    public List<(string Key, string Locale, string DisplayName, Dictionary<string, object?> Properties)> LanguageVersions { get; } = [];
    public Task<OptimizelyContentResult> UpdateLanguageVersionAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default)
    {
        LanguageVersions.Add((contentKey, locale, displayName, new Dictionary<string, object?>(properties)));
        return Task.FromResult(new OptimizelyContentResult { Key = contentKey });
    }

    /// <summary>Items published, with the locale.</summary>
    public List<(string Key, string Locale)> Published { get; } = [];
    public Task<bool> PublishAsync(string contentKey, string locale, CancellationToken cancellationToken = default)
    {
        Published.Add((contentKey, locale));
        return Task.FromResult(true);
    }

    public Task<OptimizelyContentResult> CreateContentAsync(OptimizelyCreateContentRequest request, CancellationToken cancellationToken = default)
    {
        Created.Add(request);
        return Task.FromResult(new OptimizelyContentResult { Key = $"cms{Created.Count}", ContentType = request.ContentType });
    }

    /// <summary>When true, GetChildrenAsync lists what was created in a container (like the real CMS).</summary>
    public bool ListCreatedChildren { get; set; }

    /// <summary>Items that already exist in a container before the run (container key → items).</summary>
    public Dictionary<string, List<OptimizelyChildItem>> ExistingChildren { get; } = new();

    public Task<IReadOnlyList<OptimizelyChildItem>> GetChildrenAsync(string containerKey, string locale, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OptimizelyChildItem>>((ExistingChildren.TryGetValue(containerKey, out var existing) ? existing : [])
            .Concat(!ListCreatedChildren ? [] : Created
                .Select((c, i) => (c, key: $"cms{i + 1}"))
                .Where(x => x.c.Container == containerKey)
                .Select(x => new OptimizelyChildItem { Key = x.key, ContentType = x.c.ContentType, DisplayName = x.c.DisplayName }))
            .ToList());

    /// <summary>Parent of existing items (key → container key), and the moves the migrator made.</summary>
    public Dictionary<string, string> Containers { get; } = new();
    public List<(string Key, string Container)> Moves { get; } = [];

    public Task<string?> GetContainerAsync(string contentKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(Containers.TryGetValue(contentKey, out var c) ? c : null);

    public Task MoveAsync(string contentKey, string containerKey, CancellationToken cancellationToken = default)
    {
        Moves.Add((contentKey, containerKey));
        Containers[contentKey] = containerKey;
        return Task.CompletedTask;
    }

    public List<(string Key, Dictionary<string, object?> Properties)> Updated { get; } = [];

    public Task<OptimizelyContentResult> UpdateContentAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default)
    {
        Updated.Add((contentKey, new Dictionary<string, object?>(properties)));
        return Task.FromResult(new OptimizelyContentResult { Key = contentKey });
    }

    public Task<OptimizelyMediaUploadResult> UploadMediaAsync(string fileName, string contentType, byte[] data, string containerKey, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("media must go to the DAM");
}

/// <summary>CMS client that fails the test if a media-only run touches the CMS.</summary>
public sealed class NoCms : IOptimizelyClient
{
    public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<OptimizelyContentResult> CreateContentAsync(OptimizelyCreateContentRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("CMS must not be called");
    public Task<OptimizelyContentResult> UpdateContentAsync(string contentKey, string locale, string displayName, Dictionary<string, object?> properties, CancellationToken cancellationToken = default) => throw new InvalidOperationException("CMS must not be called");
    public Task<OptimizelyMediaUploadResult> UploadMediaAsync(string fileName, string contentType, byte[] data, string containerKey, CancellationToken cancellationToken = default) => throw new InvalidOperationException("CMS must not be called");
}
