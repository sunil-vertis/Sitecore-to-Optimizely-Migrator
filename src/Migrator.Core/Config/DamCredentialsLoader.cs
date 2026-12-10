using System.Text.Json;
using Migrator.Core.Models;

namespace Migrator.Core.Config;

public static class DamCredentialsLoader
{
    public const string FileName = "cmp.secrets.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static DamCredentials Load(string? appRoot = null)
    {
        var path = OptimizelyCredentialsLoader.FindConfigFile(FileName, appRoot)
                   ?? throw new FileNotFoundException(
                       "Optimizely DAM (CMP) Client ID and Client Secret must be set in Config/cmp.secrets.json. " +
                       "Copy Config/cmp.secrets.sample.json and fill in clientId and clientSecret.");

        var json = File.ReadAllText(path);
        var credentials = JsonSerializer.Deserialize<DamCredentials>(json, JsonOptions)
                          ?? throw new InvalidOperationException($"DAM credentials file is empty: {path}");

        credentials.ClientId = credentials.ClientId.Trim();
        credentials.ClientSecret = credentials.ClientSecret.Trim();
        credentials.FolderId = credentials.FolderId.Trim();
        credentials.SourcePath = path;

        if (string.IsNullOrWhiteSpace(credentials.ClientId) ||
            string.IsNullOrWhiteSpace(credentials.ClientSecret))
        {
            throw new InvalidOperationException(
                $"DAM clientId and clientSecret must be non-empty in {path}.");
        }

        return credentials;
    }
}
