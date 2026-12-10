using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Migrator.Core.Abstractions;
using Migrator.Core.Models;
using Serilog;

namespace Migrator.Optimizely;

/// <summary>
/// Optimizely DAM client (CMP Open API v3, https://api.cmp.optimizely.com/v3).
/// Upload flow: GET /upload-url → POST file to the presigned URL → POST /assets.
/// Metadata: GET /fields to find field IDs, PUT /assets/{id}/fields to set values.
/// Lookup: GET /assets?fields=... (by Sitecore GUID). Folders: GET/POST /folders.
/// Move: PATCH /images|videos|raw-files/{id} with folder_id.
/// Auth: OAuth2 client_credentials at https://accounts.cmp.optimizely.com/o/oauth2/v1/token.
/// </summary>
public sealed class OptimizelyDamClient : IDamClient
{
    private readonly HttpClient _http;
    private readonly DamConnectionSettings _settings;
    private readonly ILogger _log;
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public OptimizelyDamClient(HttpClient http, DamConnectionSettings settings, ILogger? logger = null)
    {
        _http = http;
        _settings = settings;
        _log = logger ?? Log.ForContext<OptimizelyDamClient>();

        if (_http.BaseAddress is null && !string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
            _http.BaseAddress = new Uri(settings.ApiBaseUrl.TrimEnd('/') + "/");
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
            _log.Warning(ex, "DAM connection test failed");
            return false;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveFieldIdsAsync(
        IEnumerable<string> fieldNames,
        CancellationToken cancellationToken = default)
    {
        var wanted = new HashSet<string>(fieldNames.Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return found;

        string? next = "fields?offset=0&page_size=100";
        for (var page = 0; page < 50 && !string.IsNullOrEmpty(next) && found.Count < wanted.Count; page++)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, next, body: null, cancellationToken);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in data.EnumerateArray())
                {
                    var name = GetString(field, "name");
                    var id = GetString(field, "id");
                    if (name is not null && id is not null && wanted.Contains(name) && !found.ContainsKey(name))
                        found[name] = id;
                }
            }

            next = doc.RootElement.TryGetProperty("pagination", out var pagination)
                ? GetString(pagination, "next")
                : null;
        }

        return found;
    }

    public async Task<DamAssetResult> UploadAssetAsync(
        string fileName,
        string contentType,
        byte[] data,
        string title,
        string? folderId,
        CancellationToken cancellationToken = default)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "file.bin" : Path.GetFileName(fileName);
        var mime = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;

        // 1. Presigned upload URL + meta fields (valid 60 minutes).
        string uploadUrl;
        string uploadKey;
        var metaFields = new List<KeyValuePair<string, string>>();
        using (var doc = await SendJsonAsync(HttpMethod.Get, "upload-url", body: null, cancellationToken))
        {
            uploadUrl = GetString(doc.RootElement, "url")
                        ?? throw new InvalidOperationException("DAM upload-url response missing 'url'.");
            if (!doc.RootElement.TryGetProperty("upload_meta_fields", out var meta) || meta.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("DAM upload-url response missing 'upload_meta_fields'.");

            foreach (var prop in meta.EnumerateObject())
                metaFields.Add(new(prop.Name, prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.GetRawText()));

            uploadKey = GetString(meta, "key")
                        ?? throw new InvalidOperationException("DAM upload-url response missing 'upload_meta_fields.key'.");
        }

        // 2. POST the file to the presigned URL. Meta fields first, file last (S3 POST policy rule).
        using (var form = BuildS3PostBody(metaFields, safeName, mime, data))
        {
            // No bearer token: the presigned URL carries its own signature.
            using var uploadClient = new HttpClient(new Migrator.Core.Http.TransientRetryHandler(new HttpClientHandler())) { Timeout = TimeSpan.FromMinutes(10) };
            using var uploadResponse = await uploadClient.PostAsync(uploadUrl, form, cancellationToken);
            if (!uploadResponse.IsSuccessStatusCode)
            {
                var err = await uploadResponse.Content.ReadAsStringAsync(cancellationToken);
                throw new InvalidOperationException(
                    $"DAM file upload failed ({(int)uploadResponse.StatusCode}): {Truncate(err)}");
            }
        }

        // 3. Register the uploaded file as a library asset.
        var assetTitle = string.IsNullOrWhiteSpace(title) ? safeName : title;
        if (assetTitle.Length > 100)
            assetTitle = assetTitle[..100];

        var body = new Dictionary<string, object?>
        {
            ["key"] = uploadKey,
            ["title"] = assetTitle
        };
        if (!string.IsNullOrWhiteSpace(folderId))
            body["folder_id"] = folderId;

        using var created = await SendJsonAsync(HttpMethod.Post, "assets", body, cancellationToken);
        var root = created.RootElement;
        if (GetString(root, "id") is null)
            throw new InvalidOperationException($"DAM create asset response missing 'id': {Truncate(root.GetRawText())}");

        return ParseAsset(root, GuessType(mime), folderId);
    }

    public async Task<DamAssetResult?> GetAssetAsync(
        string assetId,
        string assetType,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, $"{CollectionFor(assetType)}/{Uri.EscapeDataString(assetId)}", body: null, cancellationToken);
            return ParseAsset(doc.RootElement, assetType, null);
        }
        catch (DamApiException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    private static string CollectionFor(string assetType) => assetType.ToLowerInvariant() switch
    {
        "image" => "images",
        "video" => "videos",
        _ => "raw-files"
    };

    public async Task<IReadOnlyDictionary<string, string?>> GetFieldValuesAsync(
        string assetId,
        CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        using var doc = await SendJsonAsync(HttpMethod.Get, $"assets/{Uri.EscapeDataString(assetId)}/fields", body: null, cancellationToken);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var field in data.EnumerateArray())
            {
                var id = GetString(field, "id");
                if (id is null)
                    continue;

                string? first = null;
                if (field.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0)
                    first = v[0].ValueKind == JsonValueKind.String ? v[0].GetString() : v[0].GetRawText();
                values[id] = first;
            }
        }

        return values;
    }

    public async Task<IReadOnlyList<DamAssetResult>> FindAssetsByFieldAsync(
        string fieldId,
        string value,
        CancellationToken cancellationToken = default)
    {
        // GET /assets?fields=<base64 of [{"id": fieldId, "values": [value]}]>
        var filter = JsonSerializer.Serialize(new[] { new { id = fieldId, values = new[] { value } } });
        var encoded = Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(filter)));

        var results = new List<DamAssetResult>();
        string? next = $"assets?fields={encoded}&page_size=100";
        for (var page = 0; page < 20 && !string.IsNullOrEmpty(next); page++)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, next, body: null, cancellationToken);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in data.EnumerateArray())
                {
                    if (GetString(asset, "id") is not null)
                        results.Add(ParseAsset(asset, "raw_file", null));
                }
            }

            next = NextPage(doc);
        }

        return results;
    }

    public async Task<IReadOnlyList<DamFolder>> GetChildFoldersAsync(
        string? parentFolderId,
        CancellationToken cancellationToken = default)
    {
        var folders = new List<DamFolder>();
        string? next = string.IsNullOrEmpty(parentFolderId)
            ? "folders?page_size=100"
            : $"folders?parent_folder_id={Uri.EscapeDataString(parentFolderId)}&page_size=100";

        for (var page = 0; page < 200 && !string.IsNullOrEmpty(next); page++)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, next, body: null, cancellationToken);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in data.EnumerateArray())
                {
                    var folder = ParseFolder(f);
                    if (folder is null)
                        continue;

                    // Without a parent filter the API lists every folder; keep the direct children only.
                    var parent = string.IsNullOrEmpty(folder.ParentFolderId) ? null : folder.ParentFolderId;
                    var wanted = string.IsNullOrEmpty(parentFolderId) ? null : parentFolderId;
                    if (string.Equals(parent, wanted, StringComparison.Ordinal))
                        folders.Add(folder);
                }
            }

            next = NextPage(doc);
        }

        return folders;
    }

    public async Task<DamFolder> CreateFolderAsync(
        string name,
        string? parentFolderId,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?> { ["name"] = name };
        if (!string.IsNullOrEmpty(parentFolderId))
            body["parent_folder_id"] = parentFolderId;

        using var doc = await SendJsonAsync(HttpMethod.Post, "folders", body, cancellationToken);
        return ParseFolder(doc.RootElement)
               ?? throw new InvalidOperationException($"DAM create folder response missing 'id': {Truncate(doc.RootElement.GetRawText())}");
    }

    public async Task MoveAssetAsync(
        string assetId,
        string assetType,
        string folderId,
        CancellationToken cancellationToken = default)
    {
        // PATCH /images/{id}, /videos/{id} or /raw-files/{id} with folder_id.
        using var _ = await SendJsonAsync(
            HttpMethod.Patch,
            $"{CollectionFor(assetType)}/{Uri.EscapeDataString(assetId)}",
            new Dictionary<string, object?> { ["folder_id"] = folderId },
            cancellationToken);
    }

    public async Task SetTextFieldsAsync(
        string assetId,
        IReadOnlyDictionary<string, string> valuesByFieldId,
        CancellationToken cancellationToken = default)
    {
        var assetPath = $"assets/{Uri.EscapeDataString(assetId)}/fields";

        // PUT /assets/{id}/fields replaces every field on the asset, and PUT .../fields/{fieldId}
        // only works for fields the asset already has. So read the current fields, keep the
        // ones we are not setting, and send them back together with ours.
        var fields = new List<object>();
        using (var current = await SendJsonAsync(HttpMethod.Get, assetPath, body: null, cancellationToken))
        {
            if (current.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in data.EnumerateArray())
                {
                    var id = GetString(field, "id");
                    if (id is null || valuesByFieldId.ContainsKey(id))
                        continue;

                    fields.Add(new Dictionary<string, object?>
                    {
                        ["id"] = id,
                        ["type"] = GetString(field, "type"),
                        ["values"] = field.TryGetProperty("values", out var v) ? v.Clone() : null
                    });
                }
            }
        }

        foreach (var (fieldId, value) in valuesByFieldId)
        {
            fields.Add(new Dictionary<string, object?>
            {
                ["id"] = fieldId,
                ["type"] = "text",
                ["values"] = new[] { value }
            });
        }

        using var _ = await SendJsonAsync(
            HttpMethod.Put,
            assetPath,
            new Dictionary<string, object?> { ["fields"] = fields },
            cancellationToken);
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string relativeOrAbsoluteUrl,
        object? body,
        CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);

        using var request = new HttpRequestMessage(method, relativeOrAbsoluteUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new DamApiException(
                (int)response.StatusCode,
                $"DAM {method} {relativeOrAbsoluteUrl} failed ({(int)response.StatusCode}): {Truncate(payload)}");
        }

        return JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
    }

    private async Task EnsureTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt.AddMinutes(-2))
            return;

        if (string.IsNullOrWhiteSpace(_settings.ClientId) || string.IsNullOrWhiteSpace(_settings.ClientSecret))
            throw new InvalidOperationException("DAM ClientId and ClientSecret are required (Config/cmp.secrets.json).");

        // CMP's token endpoint takes a JSON body.
        var tokenBody = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = _settings.ClientId,
            ["client_secret"] = _settings.ClientSecret
        });

        using var tokenClient = new HttpClient();
        using var content = new StringContent(tokenBody, Encoding.UTF8, "application/json");
        using var response = await tokenClient.PostAsync(_settings.TokenUrl, content, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"DAM token request failed ({(int)response.StatusCode}): {Truncate(payload)}");

        using var doc = JsonDocument.Parse(payload);
        _accessToken = GetString(doc.RootElement, "access_token");
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var e) ? e : 3600;
        _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);

        if (string.IsNullOrEmpty(_accessToken))
            throw new InvalidOperationException("DAM token response did not include access_token.");
    }

    /// <summary>
    /// Builds the multipart/form-data body by hand. .NET's MultipartFormDataContent quotes the
    /// boundary and adds filename*= and per-part Content-Type headers; S3 rejects that with
    /// "Malformed multipart body".
    /// </summary>
    private static ByteArrayContent BuildS3PostBody(
        IEnumerable<KeyValuePair<string, string>> fields,
        string fileName,
        string mime,
        byte[] data)
    {
        var boundary = "----DamUpload" + Guid.NewGuid().ToString("N");
        var asciiName = new string(fileName.Select(c => c < 128 && c != '"' && c != '\\' ? c : '_').ToArray());

        using var ms = new MemoryStream(data.Length + 4096);
        void Write(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            ms.Write(bytes, 0, bytes.Length);
        }

        foreach (var kv in fields)
        {
            Write($"--{boundary}\r\n");
            Write($"Content-Disposition: form-data; name=\"{kv.Key}\"\r\n\r\n");
            Write(kv.Value);
            Write("\r\n");
        }

        Write($"--{boundary}\r\n");
        Write($"Content-Disposition: form-data; name=\"file\"; filename=\"{asciiName}\"\r\n");
        Write($"Content-Type: {mime}\r\n\r\n");
        ms.Write(data, 0, data.Length);
        Write($"\r\n--{boundary}--\r\n");

        var content = new ByteArrayContent(ms.ToArray());
        // Unquoted boundary: S3 does not accept boundary="...".
        content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        return content;
    }

    private static DamAssetResult ParseAsset(JsonElement asset, string fallbackType, string? fallbackFolderId)
    {
        string? url = null;
        if (asset.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            string.Equals(GetString(content, "type"), "url", StringComparison.OrdinalIgnoreCase))
        {
            url = GetString(content, "value");
        }

        DateTimeOffset? createdAt = DateTimeOffset.TryParse(GetString(asset, "created_at"), out var c) ? c : null;
        return new DamAssetResult
        {
            Id = GetString(asset, "id")!,
            Type = GetString(asset, "type") ?? fallbackType,
            Url = url,
            FolderId = asset.TryGetProperty("folder_id", out _) ? GetString(asset, "folder_id") : fallbackFolderId,
            Title = GetString(asset, "title"),
            CreatedAt = createdAt,
            IsArchived = asset.TryGetProperty("is_archived", out var arch) && arch.ValueKind == JsonValueKind.True
        };
    }

    private static DamFolder? ParseFolder(JsonElement f)
    {
        var id = GetString(f, "id");
        if (id is null)
            return null;

        return new DamFolder
        {
            Id = id,
            Name = GetString(f, "name") ?? "",
            ParentFolderId = GetString(f, "parent_folder_id"),
            Path = GetString(f, "path")
        };
    }

    private static string? NextPage(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("pagination", out var pagination) ? GetString(pagination, "next") : null;

    private static string GuessType(string mime) =>
        mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image"
        : mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video"
        : "raw_file";

    private static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500] + "…";
}
