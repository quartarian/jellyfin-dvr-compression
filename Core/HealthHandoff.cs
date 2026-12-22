using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DvrCompression;

internal static class HealthHandoff
{
    private static void RequireColumns(SqliteCommand cmd, string table, params string[] required)
    {
        // Table names come only from the fixed transfer contract below.
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        using var reader = cmd.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) columns.Add(reader.GetString(1));
        if (columns.Count == 0) throw new InvalidDataException($"Recording Health is missing table {table}");
        foreach (var column in required)
            if (!columns.Contains(column)) throw new InvalidDataException($"Recording Health is missing column {table}.{column}");
    }

    public static void Transfer(SqliteConnection db, string oldId, string oldPath,
        string newId, string newPath, long size)
    {
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "PRAGMA user_version";
        var version = (long)cmd.ExecuteScalar()!;
        if (version < 4) throw new InvalidDataException($"Recording Health schema v{version} predates required v4");
        RequireColumns(cmd, "recordings", "item_id", "path", "size", "recorded_at", "date_source");
        RequireColumns(cmd, "scans", "item_id");
        RequireColumns(cmd, "damage", "item_id");
        RequireColumns(cmd, "jobs", "item_id", "path", "size", "updated_at");
        RequireColumns(cmd, "captures", "item_id", "path", "size");
        cmd.Parameters.AddWithValue("$old", oldId);
        cmd.Parameters.AddWithValue("$new", newId);
        cmd.Parameters.AddWithValue("$path", oldPath);
        cmd.Parameters.AddWithValue("$output", newPath);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.CommandText = """
            SELECT 1 FROM recordings WHERE (item_id=$old AND path<>$path) OR (path=$path AND item_id<>$old)
            UNION ALL SELECT 1 FROM captures WHERE path=$path AND item_id<>$old
            UNION ALL SELECT 1 FROM jobs WHERE (item_id=$old AND path<>$path) OR (path=$path AND item_id<>$old)
            """;
        if (cmd.ExecuteScalar() != null) throw new InvalidDataException("Recording Health identity conflict");

        // Keep foreign keys enabled. Both parents must exist while moving the children;
        // the new path is distinct, so neither UNIQUE constraint needs to be relaxed.
        cmd.CommandText = """
            INSERT INTO recordings(item_id,path,size,recorded_at,date_source)
                SELECT $new,$output,$size,recorded_at,date_source FROM recordings
                WHERE item_id=$old AND $old<>$new;
            UPDATE scans SET item_id=$new WHERE item_id=$old;
            UPDATE damage SET item_id=$new WHERE item_id=$old;
            UPDATE jobs SET item_id=$new,path=$output,size=$size,updated_at=CURRENT_TIMESTAMP WHERE item_id=$old;
            UPDATE captures SET item_id=$new,path=$output,size=$size WHERE path=$path;
            DELETE FROM recordings WHERE item_id=$old AND $old<>$new;
            UPDATE recordings SET path=$output,size=$size WHERE item_id=$old AND $old=$new;
            """;
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }
}
