using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DvrCompression;

internal static class HealthHandoff
{
    public static void Transfer(SqliteConnection db, string oldId, string oldPath,
        string newId, string newPath, long size)
    {
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "PRAGMA user_version";
        if ((long)cmd.ExecuteScalar()! != 4) throw new InvalidDataException("Expected Recording Health schema v4");
        cmd.Parameters.AddWithValue("$old", oldId);
        cmd.Parameters.AddWithValue("$new", newId);
        cmd.Parameters.AddWithValue("$path", oldPath);
        cmd.Parameters.AddWithValue("$output", newPath);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.CommandText = "SELECT 1 FROM recordings WHERE (item_id=$old AND path<>$path) OR (path=$path AND item_id<>$old)";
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
