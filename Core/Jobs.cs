using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed record Source(string Path, long Size, long Mtime)
{
    public static Source? Inspect(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.LinkTarget == null && file.Length > 0
            ? new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks) : null;
    }
}

internal sealed class Jobs(string file)
{
    private readonly ConcurrentDictionary<long, int> _progress = new();

    public void Report(long id, int percent) => _progress[id] = percent;

    // A failed transfer with a healthy worker consumes this job's attempt.
    public void TransferFailed(long id, string reason)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        // Each transition into probing already charged one attempt.
        cmd.CommandText = """
            UPDATE jobs SET state=CASE WHEN attempts>=3 THEN 'failed' ELSE 'queued' END,
                error=$reason, output_path=NULL, updated_at=CURRENT_TIMESTAMP
            WHERE job_id=$id AND state IN ('probing','encoding','verifying')
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$reason", reason);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Job is not running");
        _progress.TryRemove(id, out _);
    }

    public bool StartCaptionRetry(long id)
    {
        // Persist the mode with the new attempt. An outage during the retry must
        // resume without A/53 rather than repeatedly crashing the same encoder.
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs SET attempts=attempts+1, captions=$warning,
                decision_json=json_set(decision_json,'$.captionWarning',$warning), updated_at=CURRENT_TIMESTAMP
            WHERE job_id=$id AND state='encoding' AND attempts<3 AND json_extract(decision_json,'$.captionWarning') IS NULL
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$warning", EncoderArguments.CaptionWarning);
        if (cmd.ExecuteNonQuery() != 1) return false;
        _progress.TryRemove(id, out _);
        return true;
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        var version = (long)cmd.ExecuteScalar()!;
        if (version > 3) throw new InvalidDataException("Unsupported jobs schema");
        cmd.CommandText = "PRAGMA journal_mode=WAL";
        cmd.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        if (version == 1)
        {
            // SQLite cannot extend the existing state CHECK in place.
            cmd.CommandText = "ALTER TABLE jobs RENAME TO jobs_v1";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS jobs(
                job_id INTEGER PRIMARY KEY, item_id TEXT, path TEXT NOT NULL,
                size INTEGER NOT NULL, mtime INTEGER NOT NULL, recorded_end TEXT NOT NULL,
                state TEXT NOT NULL DEFAULT 'queued' CHECK(state IN
                    ('queued','probing','encoding','verifying','staged','replacing','replaced','replace_failed','failed','skipped','cancelled')),
                cadence TEXT, decision_json TEXT, worker TEXT, attempts INTEGER NOT NULL DEFAULT 0,
                error TEXT, output_path TEXT, output_size INTEGER,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                captions TEXT NOT NULL DEFAULT 'unknown', fingerprint TEXT, output_hash TEXT, new_item_id TEXT,
                publish_intent INTEGER NOT NULL DEFAULT 0,
                UNIQUE(path,size,mtime)
            );
            CREATE TABLE IF NOT EXISTS job_events(
                event_id INTEGER PRIMARY KEY, job_id INTEGER NOT NULL, action TEXT NOT NULL,
                source_size INTEGER, output_size INTEGER, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            CREATE TRIGGER IF NOT EXISTS record_transition AFTER UPDATE OF state ON jobs
            BEGIN
                INSERT INTO job_events(job_id,action,source_size,output_size)
                VALUES(new.job_id,new.state || coalesce(': ' || new.error,''),new.size,new.output_size);
            END;
            PRAGMA user_version=3;
            """;
        cmd.ExecuteNonQuery();
        if (version == 2)
        {
            cmd.CommandText = "ALTER TABLE jobs ADD COLUMN publish_intent INTEGER NOT NULL DEFAULT 0";
            cmd.ExecuteNonQuery();
        }
        if (version == 1)
        {
            cmd.CommandText = """
                INSERT INTO jobs(job_id,item_id,path,size,mtime,recorded_end,state,cadence,decision_json,
                    worker,attempts,error,output_path,output_size,created_at,updated_at)
                SELECT job_id,item_id,path,size,mtime,recorded_end,state,cadence,decision_json,
                    worker,attempts,error,output_path,output_size,created_at,updated_at FROM jobs_v1;
                DROP TABLE jobs_v1;
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Log(long id, string action)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO job_events(job_id,action,source_size,output_size)
            SELECT job_id,$action,size,output_size FROM jobs WHERE job_id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$action", action);
        cmd.ExecuteNonQuery();
    }

    public long SavedBytes()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT coalesce(sum(size-output_size),0) FROM jobs WHERE state='replaced'";
        return (long)cmd.ExecuteScalar()!;
    }

    public void Recover()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs SET state='queued', attempts=max(0,attempts-1), error='Server restarted', updated_at=CURRENT_TIMESTAMP
            WHERE state IN ('probing','encoding','verifying');
            UPDATE jobs SET state='replace_failed', error='Interrupted replacement; inspect both paths', updated_at=CURRENT_TIMESTAMP
            WHERE state='replacing'
            """;
        cmd.ExecuteNonQuery();
    }

    public void Enqueue(Source source, string? itemId, DateTime? recordedEnd = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO jobs(item_id,path,size,mtime,recorded_end) VALUES($item,$path,$size,$mtime,$end)
            ON CONFLICT(path,size,mtime) DO UPDATE SET recorded_end=excluded.recorded_end
            WHERE jobs.state='queued' AND jobs.recorded_end<>excluded.recorded_end
            """;
        cmd.Parameters.AddWithValue("$item", (object?)itemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", source.Path);
        cmd.Parameters.AddWithValue("$size", source.Size);
        cmd.Parameters.AddWithValue("$mtime", source.Mtime);
        cmd.Parameters.AddWithValue("$end", (recordedEnd ?? new DateTime(source.Mtime, DateTimeKind.Utc)).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<(long Id, Source Source)> Pending()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT job_id,path,size,mtime FROM jobs WHERE state='queued' ORDER BY recorded_end DESC,job_id";
        using var r = cmd.ExecuteReader();
        var result = new List<(long, Source)>();
        while (r.Read()) result.Add((r.GetInt64(0), new Source(r.GetString(1), r.GetInt64(2), r.GetInt64(3))));
        return result;
    }

    // Only a successful verification can commit a staged row with explicit publish intent.
    public Publication? NextPublication()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT job_id,path,size,mtime,fingerprint,output_path,output_size,output_hash,item_id
            FROM jobs WHERE state='staged' AND publish_intent=1 ORDER BY updated_at,job_id LIMIT 1
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new(r.GetInt64(0), new(r.GetString(1), r.GetInt64(2), r.GetInt64(3)),
            r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8));
    }

    // Skip and dispatch are competing conditional writes. A stale scheduler snapshot
    // must not start a skipped job or throw and cancel unrelated workers.
    public bool TryClaim(long id, string worker, DateTime cutoff) => TryClaim(id, worker, cutoff, out _);

    public bool TryClaim(long id, string worker, DateTime cutoff, out bool captionRetry)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs SET state='probing',worker=$worker,attempts=attempts+1,error=NULL,updated_at=CURRENT_TIMESTAMP
            WHERE job_id=$id AND state='queued' AND recorded_end >= $cutoff
            RETURNING CASE WHEN json_valid(decision_json) THEN json_extract(decision_json,'$.captionWarning') END
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$worker", worker);
        cmd.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));
        using var reader = cmd.ExecuteReader();
        var claimed = reader.Read();
        captionRetry = claimed && !reader.IsDBNull(0);
        return claimed;
    }

    public bool Skip(long id) => AdminUpdate(id, """
        UPDATE jobs SET state='skipped',error='Skipped by administrator',updated_at=CURRENT_TIMESTAMP
        WHERE job_id=$id AND state='queued'
        """);

    public bool Retry(long id) => AdminUpdate(id, """
        UPDATE jobs SET state='queued',attempts=0,error=NULL,worker=NULL,decision_json=NULL,captions='unknown',updated_at=CURRENT_TIMESTAMP
        WHERE job_id=$id AND state IN ('failed','skipped')
        """);

    private bool AdminUpdate(long id, string sql)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() == 1;
    }

    public HashSet<Source> AlreadyHandled()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path,size,mtime FROM jobs WHERE state <> 'queued'";
        using var r = cmd.ExecuteReader();
        var result = new HashSet<Source>();
        while (r.Read()) result.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
        return result;
    }

    public void Move(long id, string state, string? error = null, Cadence? cadence = null,
        string? decision = null, string? output = null, long? bytes = null,
        string? captions = null, string? fingerprint = null, string? outputHash = null, string? newItemId = null,
        bool publishIntent = false)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs SET state=$next, updated_at=CURRENT_TIMESTAMP, error=$error,
                attempts=CASE WHEN $next='queued' THEN max(0,attempts-1) ELSE attempts END,
                cadence=coalesce($cadence,cadence), decision_json=coalesce($decision,decision_json),
                output_path=CASE WHEN $next='queued' THEN $output ELSE coalesce($output,output_path) END,
                output_size=coalesce($bytes,output_size),
                captions=coalesce($captions,captions), fingerprint=coalesce($fingerprint,fingerprint),
                output_hash=coalesce($hash,output_hash), new_item_id=coalesce($newItem,new_item_id),
                publish_intent=CASE WHEN $next='staged' THEN $intent ELSE publish_intent END
            WHERE job_id=$id AND (
                (state='queued' AND $next='cancelled') OR
                (state='probing' AND $next='encoding') OR
                (state='encoding' AND $next='verifying') OR
                (state='verifying' AND $next='staged') OR
                (state='staged' AND $next IN ('replacing','replace_failed')) OR
                (state='replacing' AND $next IN ('replaced','replace_failed')) OR
                (state IN ('probing','encoding','verifying') AND $next IN ('queued','failed','cancelled'))
            )
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$next", state);
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cadence", (object?)cadence?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$decision", (object?)decision ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$output", (object?)output ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$bytes", (object?)bytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$captions", (object?)captions ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fingerprint", (object?)fingerprint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hash", (object?)outputHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$newItem", (object?)newItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$intent", publishIntent);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException($"Invalid job transition: {id} → {state}");
        if (state != "verifying") _progress.TryRemove(id, out _);
    }

    public List<Dictionary<string, object?>> Recent()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT * FROM jobs ORDER BY updated_at DESC,job_id DESC LIMIT 200";
        using var r = cmd.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < r.FieldCount; ++i) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            row["progress"] = row["state"] is "staged" or "replacing" or "replaced" or "replace_failed"
                ? 100 : _progress.GetValueOrDefault((long)row["job_id"]!);
            if (row["state"] is "replaced" && row["output_size"] is long bytes)
                row["saved_bytes"] = (long)row["size"]! - bytes;
            rows.Add(row);
        }

        return rows;
    }
}
