using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Migrator.Core.Abstractions;
using Migrator.Core.Models;
using Serilog;

namespace Migrator.Optimizely;

/// <summary>
/// Optimizely CMS SaaS Content Management REST API client.
/// Auth: OAuth2 client_credentials against /oauth/token with scope api:admin.
/// Docs: https://docs.optimizely.com/cms-saas/docs/manage-content-using-the-rest-api
/// </summary>
public sealed class OptimizelyCmsClient : IOptimizelyClient
{
    private readonly HttpClient _http;
    private readonly OptimizelyConnectionSettings _settings;
    private readonly ILogger _log;
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public OptimizelyCmsClient(HttpClient http, OptimizelyConnectionSettings settings, ILogger? logger = null)
    {
        _http = http;
        _settings = settings;
        _log = logger ?? Log.ForContext<OptimizelyCmsClient>();

        if (_http.BaseAddress is null && !string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
            _http.BaseAddress = new Uri(EnsureTrailingSlash(settings.ApiBaseUrl));
    }

    public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureTokenAsync(cancellationToken);
            return !string.IsNullOrEmpty(_accessToken);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Optimizely connection test failed");
            return false;
        }
    }

    public async Task<OptimizelyContentResult> CreateContentAsync(
        OptimizelyCreateContentRequest request,
        CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);

        var properties = new Dictionary<string, object?>();
        foreach (var kv in request.Properties)
            properties[kv.Key] = new Dictionary<string, object?> { ["value"] = kv.Value };

        // SysContentFolder / _folder types have no locale branches.
        var initialVersion = new Dictionary<string, object?>
        {
            ["displayName"] = request.DisplayName,
            ["properties"] = properties
        };
        if (!request.IsFolder)
            initialVersion["locale"] = request.Locale;

        var body = new Dictionary<string, object?>
        {
            ["contentType"] = request.ContentType,
            ["container"] = request.Container,
            ["initialVersion"] = initialVersion
        };

        if (!string.IsNullOrWhiteSpace(request.Key))
            body["key"] = request.Key;

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "content")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        httpRequest.Headers.TryAddWithoutValidation("Prefer", "return=representation");

        using var response = await _http.SendAsync(httpRequest, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Create content failed ({(int)response.StatusCode}): {payload}");

        using var doc = JsonDocument.Parse(payload);
        var key = doc.RootElement.TryGetProperty("key", out var k) ? k.GetString() : null;
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException($"Create content response missing key: {payload}");

        return new OptimizelyContentResult
        {
            Key = key,
            ContentType = request.ContentType,
            DisplayName = request.DisplayName
        };
    }

    public async Task<IReadOnlyList<OptimizelyChildItem>> GetChildrenAsync(
        string containerKey,
        string locale,
        CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);

        var children = new List<OptimizelyChildItem>();
        for (var page = 0; ; page++)
        {
            using var list = await GetJsonAsync($"content/{containerKey}/items?pageSize=100&pageIndex={page}", cancellationToken);
            if (list is null || !list.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                break;

            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                var key = item.TryGetProperty("key", out var k) ? k.GetString() : null;
                if (string.IsNullOrEmpty(key))
                    continue;
                var contentType = item.TryGetProperty("contentType", out var ct) ? ct.GetString() : null;

                // The list has no names; the latest version in the locale has displayName and routeSegment.
                // Folders have no locale versions, so fall back to any version.
                string? displayName = null, routeSegment = null;
                foreach (var query in new[] { $"?locales={Uri.EscapeDataString(locale)}&pageSize=1", "?pageSize=1" })
                {
                    using var versions = await GetJsonAsync($"content/{key}/versions{query}", cancellationToken);
                    if (versions is not null
                        && versions.RootElement.TryGetProperty("items", out var vs)
                        && vs.ValueKind == JsonValueKind.Array
                        && vs.GetArrayLength() > 0)
                    {
                        var v = vs[0];
                        displayName = v.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
                        routeSegment = v.TryGetProperty("routeSegment", out var rs) ? rs.GetString() : null;
                        break;
                    }
                }

                children.Add(new OptimizelyChildItem { Key = key, ContentType = contentType, DisplayName = displayName, RouteSegment = routeSegment });
            }

            var total = list.RootElement.TryGetProperty("totalCount", out var tc) && tc.TryGetInt32(out var t) ? t : 0;
            if (count == 0 || children.Count >= total)
                break;
        }

        return children;
    }

    public async Task<bool> PublishAsync(string contentKey, string locale, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);

        // Newest version in the locale (the list is not guaranteed to be sorted, so take the highest number).
        string? version = null, status = null;
        long best = -1;
        using (var versions = await GetJsonAsync($"content/{contentKey}/versions?locales={Uri.EscapeDataString(locale)}&pageSize=100", cancellationToken))
        {
            if (versions is null || !versions.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var v in items.EnumerateArray())
            {
                var id = v.TryGetProperty("version", out var vv) ? vv.GetString() : null;
                if (id is null || !long.TryParse(id, out var n) || n <= best)
                    continue;
                best = n;
                version = id;
                status = v.TryGetProperty("status", out var st) ? st.GetString() : null;
            }
        }

        if (version is null || string.Equals(status, "published", StringComparison.OrdinalIgnoreCase))
            return false;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"content/{contentKey}/versions/{version}:publish")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Publish failed ({(int)response.StatusCode}): {payload}");
        }

        return true;
    }

    public async Task<OptimizelyChildItem?> GetItemAsync(string contentKey, string locale, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var doc = await GetJsonAsync($"content/{contentKey}", cancellationToken);
        if (doc is null)
            return null;
        var contentType = doc.RootElement.TryGetProperty("contentType", out var ct) ? ct.GetString() : null;
        string? displayName = null, routeSegment = null;
        foreach (var query in new[] { $"?locales={Uri.EscapeDataString(locale)}&pageSize=1", "?pageSize=1" })
        {
            using var versions = await GetJsonAsync($"content/{contentKey}/versions{query}", cancellationToken);
            if (versions is not null && versions.RootElement.TryGetProperty("items", out var vs)
                && vs.ValueKind == JsonValueKind.Array && vs.GetArrayLength() > 0)
            {
                displayName = vs[0].TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
                routeSegment = vs[0].TryGetProperty("routeSegment", out var rs) ? rs.GetString() : null;
                break;
            }
        }
        return new OptimizelyChildItem { Key = contentKey, ContentType = contentType, DisplayName = displayName, RouteSegment = routeSegment };
    }

    public async Task<string?> GetContainerAsync(string contentKey, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var doc = await GetJsonAsync($"content/{contentKey}", cancellationToken);
        return doc is not null && doc.RootElement.TryGetProperty("container", out var c) ? c.GetString() : null;
    }

    public async Task MoveAsync(string contentKey, string containerKey, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"content/{contentKey}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["container"] = containerKey }),
                Encoding.UTF8,
                "application/merge-patch+json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Move failed ({(int)response.StatusCode}): {payload}");
        }
    }

    public async Task<OptimizelyTypeSchema?> GetContentTypeSchemaAsync(string typeKey, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"contenttypes/{Uri.EscapeDataString(typeKey)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return new OptimizelyTypeSchema { Key = typeKey, Exists = false };
        if (!response.IsSuccessStatusCode)
            return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var schema = new OptimizelyTypeSchema { Key = typeKey };
        if (doc.RootElement.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in props.EnumerateObject())
            {
                var type = p.Value.TryGetProperty("type", out var t) ? t.GetString() : null;
                var holder = type == "array" && p.Value.TryGetProperty("items", out var items) ? items : p.Value;
                var allowed = holder.TryGetProperty("allowedTypes", out var a) && a.ValueKind == JsonValueKind.Array
                    ? a.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList()
                    : [];
                schema.Properties[p.Name] = new OptimizelyPropertySchema
                {
                    Type = type,
                    AllowedTypes = allowed,
                    ItemType = type == "array" && holder.TryGetProperty("type", out var it) ? it.GetString() : null,
                    ItemContentType = type == "array" && holder.TryGetProperty("contentType", out var ict) && ict.ValueKind == JsonValueKind.String ? ict.GetString() : null,
                    IsLocalized = p.Value.TryGetProperty("isLocalized", out var loc) && loc.ValueKind == JsonValueKind.True,
                    Choices = p.Value.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array
                        ? en.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("value", out var ev) ? ev.ToString() : e.ToString()).ToList()
                        : []
                };
            }
        }
        return schema;
    }

    public async Task<string?> GetContentTypeAsync(string contentKey, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var doc = await GetJsonAsync($"content/{contentKey}", cancellationToken);
        return doc is not null && doc.RootElement.TryGetProperty("contentType", out var ct) ? ct.GetString() : null;
    }

    public async Task<bool> ContentExistsAsync(string contentKey, CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"content/{contentKey}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _http.SendAsync(request, cancellationToken);
        // Only a definite "not found / gone" counts as deleted; other errors keep the mapping.
        return response.StatusCode is not (System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone);
    }

    /// <summary>GET that returns null for a non-success status (for example a folder without locale versions).</summary>
    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _log.Debug("GET {Path} returned {Status}", path, (int)response.StatusCode);
            return null;
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(payload);
    }

    public Task<OptimizelyContentResult> UpdateContentAsync(
        string contentKey,
        string locale,
        string displayName,
        Dictionary<string, object?> properties,
        CancellationToken cancellationToken = default) =>
        SaveVersionAsync(contentKey, locale, displayName, properties, languageVersion: false, cancellationToken);

    public Task<OptimizelyContentResult> UpdateLanguageVersionAsync(
        string contentKey,
        string locale,
        string displayName,
        Dictionary<string, object?> properties,
        CancellationToken cancellationToken = default) =>
        SaveVersionAsync(contentKey, locale, displayName, properties, languageVersion: true, cancellationToken);

    public async Task<IReadOnlyList<string>> GetEnabledLocalesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, "locales");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return [];
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = doc.RootElement;
        var items = root.ValueKind == JsonValueKind.Array ? root
            : root.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Array ? i : default;
        if (items.ValueKind != JsonValueKind.Array)
            return [];
        return items.EnumerateArray()
            .Where(l => !l.TryGetProperty("isEnabled", out var e) || e.ValueKind != JsonValueKind.False)
            .Select(l => l.TryGetProperty("key", out var k) ? k.GetString() : null)
            .OfType<string>()
            .Where(k => k.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Saves a new version in <paramref name="locale"/>. A language version (<paramref name="languageVersion"/>) only
    /// carries the localized values: from its own latest version in that locale, never values of another language,
    /// and the URL segment of the item when the locale has no version yet.
    /// </summary>
    private async Task<OptimizelyContentResult> SaveVersionAsync(
        string contentKey,
        string locale,
        string displayName,
        Dictionary<string, object?> properties,
        bool languageVersion,
        CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);

        var props = new Dictionary<string, object?>();
        var body = new Dictionary<string, object?>();

        // A new version only holds what is sent. Start from the latest version so values that exist only in
        // the CMS (properties the mapping does not fill, styles/display settings in "composition", a binding)
        // are kept; the mapped fields below replace their old values.
        var latest = await GetLatestVersionJsonAsync(contentKey, locale, cancellationToken);
        if (languageVersion && latest is { } inLocale
            && (!inLocale.TryGetProperty("locale", out var vl) || !string.Equals(vl.GetString(), locale, StringComparison.OrdinalIgnoreCase)))
            latest = null;
        if (latest is { } current)
        {
            // Only properties the CMS type still has: an old value of a removed property would fail the save.
            var typeKey = current.TryGetProperty("contentType", out var ct) ? ct.GetString() : null;
            var defined = !string.IsNullOrEmpty(typeKey) ? await DefinedPropertiesAsync(typeKey, cancellationToken) : null;
            var localized = languageVersion && !string.IsNullOrEmpty(typeKey) ? await LocalizedPropertiesAsync(typeKey, cancellationToken) : null;
            if (current.TryGetProperty("properties", out var oldProps) && oldProps.ValueKind == JsonValueKind.Object)
                foreach (var p in oldProps.EnumerateObject())
                    if ((defined is null || defined.Contains(p.Name)) && (!languageVersion || localized?.Contains(p.Name) == true))
                        props[p.Name] = p.Value.Clone();
            foreach (var name in PreservedVersionFields)
                if (current.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    body[name] = v.Clone();
        }
        else if (languageVersion && await GetAnyVersionJsonAsync(contentKey, cancellationToken) is { } other
                 && other.TryGetProperty("routeSegment", out var segment) && segment.ValueKind == JsonValueKind.String)
        {
            // First version in this language: keep the item's URL segment rather than one made from the translated name.
            body["routeSegment"] = segment.Clone();
        }

        foreach (var kv in properties)
        {
            var existing = props.Keys.FirstOrDefault(k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null && existing != kv.Key)
                props.Remove(existing);
            props[kv.Key] = new Dictionary<string, object?> { ["value"] = kv.Value };
        }

        body["displayName"] = displayName;
        body["locale"] = locale;
        body["properties"] = props;

        // Create a new draft version then (optionally) rely on CMS UI/workflow to publish.
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"content/{contentKey}/versions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        httpRequest.Headers.TryAddWithoutValidation("Prefer", "return=representation");

        using var response = await _http.SendAsync(httpRequest, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Update content failed ({(int)response.StatusCode}): {payload}");

        return new OptimizelyContentResult
        {
            Key = contentKey,
            DisplayName = displayName
        };
    }

    /// <summary>Version fields, besides properties, that an update carries over from the latest version.</summary>
    private static readonly string[] PreservedVersionFields = ["composition", "binding", "routeSegment"];

    private readonly Dictionary<string, HashSet<string>?> _definedProperties = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Property names of a CMS content type (cached for the run); null when the type cannot be read.</summary>
    private async Task<HashSet<string>?> DefinedPropertiesAsync(string typeKey, CancellationToken cancellationToken)
    {
        if (_definedProperties.TryGetValue(typeKey, out var cached))
            return cached;
        var schema = await GetContentTypeSchemaAsync(typeKey, cancellationToken);
        var names = schema is { Exists: true } ? new HashSet<string>(schema.Properties.Keys, StringComparer.OrdinalIgnoreCase) : null;
        _definedProperties[typeKey] = names;
        return names;
    }

    private readonly Dictionary<string, HashSet<string>?> _localizedProperties = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names of the localized properties of a CMS content type (cached for the run); null when the type cannot be read.</summary>
    private async Task<HashSet<string>?> LocalizedPropertiesAsync(string typeKey, CancellationToken cancellationToken)
    {
        if (_localizedProperties.TryGetValue(typeKey, out var cached))
            return cached;
        var schema = await GetContentTypeSchemaAsync(typeKey, cancellationToken);
        var names = schema is { Exists: true }
            ? new HashSet<string>(schema.Properties.Where(p => p.Value.IsLocalized).Select(p => p.Key), StringComparer.OrdinalIgnoreCase)
            : null;
        _localizedProperties[typeKey] = names;
        return names;
    }

    /// <summary>Any one version of the item (whatever its locale), or null.</summary>
    private async Task<JsonElement?> GetAnyVersionJsonAsync(string contentKey, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"content/{contentKey}/versions?pageSize=1");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                && items.GetArrayLength() > 0)
                return items[0].Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
        }
        return null;
    }

    /// <summary>The latest version of the item in the locale (or its only version), or null when there is none.</summary>
    private async Task<JsonElement?> GetLatestVersionJsonAsync(string contentKey, string locale, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"content/{contentKey}/versions?locales={Uri.EscapeDataString(locale)}&pageSize=1");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                && items.GetArrayLength() > 0)
                return items[0].Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
        }
        return null;
    }

    public async Task<OptimizelyMediaUploadResult> UploadMediaAsync(
        string fileName,
        string contentType,
        byte[] data,
        string containerKey,
        CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);

        // CMS SaaS creates media with multipart POST /content (content JSON + file).
        // /media does not exist, and the component type Image has no altText property.
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "file.bin" : Path.GetFileName(fileName);
        var mime = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        var displayName = Path.GetFileNameWithoutExtension(safeName);
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = safeName;

        var contentJson = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["contentType"] = ResolveMediaContentType(safeName, mime),
            ["container"] = containerKey,
            ["initialVersion"] = new Dictionary<string, object?>
            {
                ["displayName"] = displayName
            }
        }, JsonOptions);

        using var form = new MultipartFormDataContent();
        var meta = new StringContent(contentJson, Encoding.UTF8, "application/json");
        form.Add(meta, "content");

        var filePart = new ByteArrayContent(data);
        filePart.Headers.ContentType = new MediaTypeHeaderValue(mime);
        form.Add(filePart, "file", safeName);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "content")
        {
            Content = form
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        httpRequest.Headers.TryAddWithoutValidation("Prefer", "return=representation");

        using var response = await _http.SendAsync(httpRequest, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Media upload failed ({(int)response.StatusCode}): {payload}");

        using var doc = JsonDocument.Parse(payload);
        var key = doc.RootElement.TryGetProperty("key", out var k) ? k.GetString() : null;
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException($"Media upload response missing key: {payload}");

        return new OptimizelyMediaUploadResult { Key = key };
    }

    private static string ResolveMediaContentType(string fileName, string mime)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".tif" or ".tiff" or ".svg" or ".avif")
            return "ImageMedia";

        if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
            ext is ".mp4" or ".webm" or ".mov" or ".m4v")
            return "VideoMedia";

        return "GenericMedia";
    }

    private async Task EnsureTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt.AddMinutes(-2))
            return;

        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            throw new InvalidOperationException("Optimizely ClientId and ClientSecret are required.");

        using var tokenClient = new HttpClient();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = _settings.ClientId,
            ["client_secret"] = _settings.ClientSecret,
            ["scope"] = _settings.Scope
        });

        using var response = await tokenClient.PostAsync(_settings.TokenUrl, content, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"OAuth token request failed ({(int)response.StatusCode}): {payload}");

        using var doc = JsonDocument.Parse(payload);
        _accessToken = doc.RootElement.GetProperty("access_token").GetString();
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);

        if (string.IsNullOrEmpty(_accessToken))
            throw new InvalidOperationException("OAuth response did not include access_token.");
    }

    private static string EnsureTrailingSlash(string url) =>
        url.EndsWith('/') ? url : url + "/";
}
