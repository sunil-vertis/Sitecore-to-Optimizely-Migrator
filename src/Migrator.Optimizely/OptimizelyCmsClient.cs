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

        if (!request.IsFolder)
            await PublishLatestVersionAsync(key, ReadVersion(doc.RootElement), cancellationToken);

        return new OptimizelyContentResult
        {
            Key = key,
            ContentType = request.ContentType,
            DisplayName = request.DisplayName
        };
    }

    public async Task<OptimizelyContentResult> UpdateContentAsync(
        string contentKey,
        string locale,
        string displayName,
        Dictionary<string, object?> properties,
        CancellationToken cancellationToken = default)
    {
        await EnsureTokenAsync(cancellationToken);

        var props = new Dictionary<string, object?>();
        foreach (var kv in properties)
            props[kv.Key] = new Dictionary<string, object?> { ["value"] = kv.Value };

        var body = new Dictionary<string, object?>
        {
            ["displayName"] = displayName,
            ["locale"] = locale,
            ["properties"] = props
        };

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

        string? version = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            using var doc = JsonDocument.Parse(payload);
            version = ReadVersion(doc.RootElement);
        }

        await PublishLatestVersionAsync(contentKey, version, cancellationToken);

        return new OptimizelyContentResult
        {
            Key = contentKey,
            DisplayName = displayName
        };
    }

    /// <summary>
    /// New versions are drafts. Publish the one just written so delivery and the CMS published view show the fields.
    /// </summary>
    private async Task PublishLatestVersionAsync(
        string contentKey,
        string? version,
        CancellationToken cancellationToken)
    {
        version ??= await GetLatestVersionAsync(contentKey, cancellationToken);
        if (string.IsNullOrEmpty(version))
            throw new InvalidOperationException($"No content version to publish for '{contentKey}'.");

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"content/{contentKey}/versions/{version}:publish")
        {
            Content = new StringContent("{\"force\":true}", Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        using var response = await _http.SendAsync(httpRequest, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Publish content failed ({(int)response.StatusCode}) for {contentKey} version {version}: {payload}");

        _log.Information("Published {Key} version {Version}", contentKey, version);
    }

    private async Task<string?> GetLatestVersionAsync(string contentKey, CancellationToken cancellationToken)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, $"content/{contentKey}/versions");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        using var response = await _http.SendAsync(httpRequest, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"List versions failed ({(int)response.StatusCode}) for {contentKey}: {payload}");

        using var doc = JsonDocument.Parse(payload);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.GetArrayLength() == 0)
            return null;

        string? latest = null;
        var latestNumber = long.MinValue;
        foreach (var item in items.EnumerateArray())
        {
            var candidate = ReadVersion(item);
            if (string.IsNullOrEmpty(candidate) || !long.TryParse(candidate, out var number))
                continue;
            if (number < latestNumber)
                continue;
            latestNumber = number;
            latest = candidate;
        }

        return latest ?? ReadVersion(items[0]);
    }

    private static string? ReadVersion(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        if (element.TryGetProperty("version", out var version))
        {
            var text = version.ValueKind == JsonValueKind.String ? version.GetString() : version.ToString();
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        if (element.TryGetProperty("initialVersion", out var initial))
            return ReadVersion(initial);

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
