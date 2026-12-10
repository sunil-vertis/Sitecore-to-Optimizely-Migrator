using Microsoft.Data.Sqlite;

namespace Migrator.Core.IdMap;

public sealed class IdMapEntry
{
    public Guid SitecoreItemId { get; init; }
    public string OptimizelyKey { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string TargetPath { get; init; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>A Sitecore media item stored in the Optimizely DAM.</summary>
public sealed class DamAssetEntry
{
    public Guid SitecoreItemId { get; init; }
    public string AssetId { get; init; } = string.Empty;
    public string AssetType { get; init; } = string.Empty;
    public string? Url { get; init; }
    public string SitecorePath { get; init; } = string.Empty;

    /// <summary>DAM library folder the asset was put in (null = not known yet).</summary>
    public string? FolderId { get; init; }

    /// <summary>True once the Sitecore Path and Sitecore GUID fields were written to the asset.</summary>
    public bool FieldsSet { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed class IdMapStore : IDisposable
{
    private readonly SqliteConnection _connection;

    public IdMapStore(string databasePath)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connection = new SqliteConnection($"Data Source={databasePath}");
        _connection.Open();
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS IdMap (
                SitecoreItemId TEXT PRIMARY KEY,
                OptimizelyKey  TEXT NOT NULL,
                ContentType    TEXT NOT NULL,
                SourcePath     TEXT NOT NULL,
                TargetPath     TEXT NOT NULL,
                UpdatedAt      TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS DamAssets (
                SitecoreItemId TEXT PRIMARY KEY,
                AssetId        TEXT NOT NULL,
                AssetType      TEXT NOT NULL,
                Url            TEXT NULL,
                SitecorePath   TEXT NOT NULL,
                FieldsSet      INTEGER NOT NULL DEFAULT 0,
                UpdatedAt      TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        // Databases created before folder mirroring have no FolderId column.
        using var check = _connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('DamAssets') WHERE name = 'FolderId'";
        if (Convert.ToInt64(check.ExecuteScalar()) == 0)
        {
            using var alter = _connection.CreateCommand();
            alter.CommandText = "ALTER TABLE DamAssets ADD COLUMN FolderId TEXT NULL";
            alter.ExecuteNonQuery();
        }
    }

    /// <summary>Forgets a DAM asset mapping (used when the asset no longer exists in the DAM).</summary>
    public void RemoveDamAsset(Guid sitecoreItemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM DamAssets WHERE SitecoreItemId = $id; DELETE FROM IdMap WHERE SitecoreItemId = $id AND ContentType LIKE 'dam:%';";
        cmd.Parameters.AddWithValue("$id", sitecoreItemId.ToString("D"));
        cmd.ExecuteNonQuery();
    }

    public DamAssetEntry? GetDamAsset(Guid sitecoreItemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT SitecoreItemId, AssetId, AssetType, Url, SitecorePath, FieldsSet, UpdatedAt, FolderId
            FROM DamAssets WHERE SitecoreItemId = $id
            """;
        cmd.Parameters.AddWithValue("$id", sitecoreItemId.ToString("D"));

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new DamAssetEntry
        {
            SitecoreItemId = Guid.Parse(reader.GetString(0)),
            AssetId = reader.GetString(1),
            AssetType = reader.GetString(2),
            Url = reader.IsDBNull(3) ? null : reader.GetString(3),
            SitecorePath = reader.GetString(4),
            FieldsSet = reader.GetInt64(5) != 0,
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(6)),
            FolderId = reader.IsDBNull(7) ? null : reader.GetString(7)
        };
    }

    public void UpsertDamAsset(DamAssetEntry entry)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO DamAssets (SitecoreItemId, AssetId, AssetType, Url, SitecorePath, FieldsSet, UpdatedAt, FolderId)
            VALUES ($id, $asset, $type, $url, $path, $fields, $ts, $folder)
            ON CONFLICT(SitecoreItemId) DO UPDATE SET
                AssetId = excluded.AssetId,
                AssetType = excluded.AssetType,
                Url = excluded.Url,
                SitecorePath = excluded.SitecorePath,
                FieldsSet = excluded.FieldsSet,
                UpdatedAt = excluded.UpdatedAt,
                FolderId = excluded.FolderId;
            """;
        cmd.Parameters.AddWithValue("$id", entry.SitecoreItemId.ToString("D"));
        cmd.Parameters.AddWithValue("$asset", entry.AssetId);
        cmd.Parameters.AddWithValue("$type", entry.AssetType);
        cmd.Parameters.AddWithValue("$url", (object?)entry.Url ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", entry.SitecorePath);
        cmd.Parameters.AddWithValue("$fields", entry.FieldsSet ? 1 : 0);
        cmd.Parameters.AddWithValue("$ts", entry.UpdatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("$folder", (object?)entry.FolderId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public string? GetOptimizelyKey(Guid sitecoreItemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT OptimizelyKey FROM IdMap WHERE SitecoreItemId = $id";
        cmd.Parameters.AddWithValue("$id", sitecoreItemId.ToString("D"));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Optimizely key of the item mapped from <paramref name="sitecorePath"/>, or null.</summary>
    public string? GetOptimizelyKeyByPath(string sitecorePath)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT OptimizelyKey FROM IdMap WHERE SourcePath = $path COLLATE NOCASE AND ContentType NOT LIKE 'dam:%' LIMIT 1";
        cmd.Parameters.AddWithValue("$path", sitecorePath.TrimEnd('/'));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>True when some Sitecore item is already mapped to this Optimizely key.</summary>
    public bool IsOptimizelyKeyMapped(string optimizelyKey)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM IdMap WHERE OptimizelyKey = $key COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("$key", optimizelyKey);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Sitecore path of another item already mapped to <paramref name="optimizelyKey"/>, or null.</summary>
    public string? OtherItemMappedTo(string optimizelyKey, Guid exceptSitecoreItemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT SourcePath FROM IdMap WHERE OptimizelyKey = $key COLLATE NOCASE AND SitecoreItemId <> $id LIMIT 1";
        cmd.Parameters.AddWithValue("$key", optimizelyKey);
        cmd.Parameters.AddWithValue("$id", exceptSitecoreItemId.ToString());
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Entries for the item at <paramref name="sitecorePath"/> and everything under it.</summary>
    public IReadOnlyList<IdMapEntry> ListUnderPath(string sitecorePath)
    {
        var path = sitecorePath.TrimEnd('/');
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT SitecoreItemId, OptimizelyKey, ContentType, SourcePath, TargetPath, UpdatedAt
            FROM IdMap
            WHERE SourcePath = $path COLLATE NOCASE OR SourcePath LIKE $prefix ESCAPE '\'
            ORDER BY length(SourcePath) - length(replace(SourcePath, '/', '')), SourcePath
            """;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$prefix", path.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "/%");

        var list = new List<IdMapEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new IdMapEntry
            {
                SitecoreItemId = Guid.Parse(reader.GetString(0)),
                OptimizelyKey = reader.GetString(1),
                ContentType = reader.GetString(2),
                SourcePath = reader.GetString(3),
                TargetPath = reader.GetString(4),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(5))
            });
        return list;
    }

    public IdMapEntry? Get(Guid sitecoreItemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT SitecoreItemId, OptimizelyKey, ContentType, SourcePath, TargetPath, UpdatedAt
            FROM IdMap WHERE SitecoreItemId = $id
            """;
        cmd.Parameters.AddWithValue("$id", sitecoreItemId.ToString("D"));

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new IdMapEntry
        {
            SitecoreItemId = Guid.Parse(reader.GetString(0)),
            OptimizelyKey = reader.GetString(1),
            ContentType = reader.GetString(2),
            SourcePath = reader.GetString(3),
            TargetPath = reader.GetString(4),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(5))
        };
    }

    public void Upsert(IdMapEntry entry)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO IdMap (SitecoreItemId, OptimizelyKey, ContentType, SourcePath, TargetPath, UpdatedAt)
            VALUES ($id, $key, $type, $src, $tgt, $ts)
            ON CONFLICT(SitecoreItemId) DO UPDATE SET
                OptimizelyKey = excluded.OptimizelyKey,
                ContentType = excluded.ContentType,
                SourcePath = excluded.SourcePath,
                TargetPath = excluded.TargetPath,
                UpdatedAt = excluded.UpdatedAt;
            """;
        cmd.Parameters.AddWithValue("$id", entry.SitecoreItemId.ToString("D"));
        cmd.Parameters.AddWithValue("$key", entry.OptimizelyKey);
        cmd.Parameters.AddWithValue("$type", entry.ContentType);
        cmd.Parameters.AddWithValue("$src", entry.SourcePath);
        cmd.Parameters.AddWithValue("$tgt", entry.TargetPath);
        cmd.Parameters.AddWithValue("$ts", entry.UpdatedAt.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public bool Remove(Guid sitecoreItemId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM IdMap WHERE SitecoreItemId = $id";
        cmd.Parameters.AddWithValue("$id", sitecoreItemId.ToString("D"));
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<IdMapEntry> GetAll()
    {
        var list = new List<IdMapEntry>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT SitecoreItemId, OptimizelyKey, ContentType, SourcePath, TargetPath, UpdatedAt
            FROM IdMap ORDER BY SourcePath
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new IdMapEntry
            {
                SitecoreItemId = Guid.Parse(reader.GetString(0)),
                OptimizelyKey = reader.GetString(1),
                ContentType = reader.GetString(2),
                SourcePath = reader.GetString(3),
                TargetPath = reader.GetString(4),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(5))
            });
        }

        return list;
    }

    public void Dispose() => _connection.Dispose();
}
