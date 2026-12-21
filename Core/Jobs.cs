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

    public void WorkerLost(long id, string reason)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        // Each transition into probing already charged one attempt.
        cmd.CommandText = """
            UPDATE jobs SET state=CASE WHEN attempts>=3 THEN 'failed' ELSE 'queued' END,
                error=$reason, output_path=NULL, updated_at=CURRENT_TIMESTAMP
            WHERE job_id=$id AND state='encoding'
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$reason", reason);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Job is not encoding");
        _progress.TryRemove(id, out _);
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
        if ((long)cmd.ExecuteScalar()! > 1) throw new InvalidDataException("Unsupported jobs schema");
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS jobs(
                job_id INTEGER PRIMARY KEY, item_id TEXT, path TEXT NOT NULL,
                size INTEGER NOT NULL, mtime INTEGER NOT NULL, recorded_end TEXT NOT NULL,
                state TEXT NOT NULL DEFAULT 'queued' CHECK(state IN
                    ('queued','probing','encoding','verifying','staged','replaced','failed','skipped','cancelled')),
                cadence TEXT, decision_json TEXT, worker TEXT, attempts INTEGER NOT NULL DEFAULT 0,
                error TEXT, output_path TEXT, output_size INTEGER,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UNIQUE(path,size,mtime)
            );
            PRAGMA user_version=1;
            """;
        cmd.ExecuteNonQuery();
    }

    public void Recover()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs SET state='queued', error='Server restarted', updated_at=CURRENT_TIMESTAMP
            WHERE state IN ('probing','encoding','verifying')
            """;
        cmd.ExecuteNonQuery();
    }

    public void Enqueue(Source source, string? itemId)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO jobs(item_id,path,size,mtime,recorded_end) VALUES($item,$path,$size,$mtime,$end)
            ON CONFLICT(path,size,mtime) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$item", (object?)itemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", source.Path);
        cmd.Parameters.AddWithValue("$size", source.Size);
        cmd.Parameters.AddWithValue("$mtime", source.Mtime);
        cmd.Parameters.AddWithValue("$end", new DateTime(source.Mtime, DateTimeKind.Utc).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<(long Id, Source Source)> Pending()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT job_id,path,size,mtime FROM jobs WHERE state='queued' ORDER BY job_id";
        using var r = cmd.ExecuteReader();
        var result = new List<(long, Source)>();
        while (r.Read()) result.Add((r.GetInt64(0), new Source(r.GetString(1), r.GetInt64(2), r.GetInt64(3))));
        return result;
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
        string? decision = null, string? output = null, long? bytes = null, string? worker = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs SET state=$next, updated_at=CURRENT_TIMESTAMP, error=$error,
                attempts=attempts+($next='probing'), worker=coalesce($worker,worker,'local'),
                cadence=coalesce($cadence,cadence), decision_json=coalesce($decision,decision_json),
                output_path=coalesce($output,output_path), output_size=$bytes
            WHERE job_id=$id AND (
                (state='queued' AND $next IN ('probing','skipped','cancelled')) OR
                (state='probing' AND $next='encoding') OR
                (state='encoding' AND $next='verifying') OR
                (state='verifying' AND $next='staged') OR
                (state IN ('probing','encoding','verifying') AND $next IN ('queued','failed','cancelled'))
            )
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$next", state);
        cmd.Parameters.AddWithValue("$worker", (object?)worker ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cadence", (object?)cadence?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$decision", (object?)decision ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$output", (object?)output ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$bytes", (object?)bytes ?? DBNull.Value);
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
            row["progress"] = row["state"] is "staged" or "replaced" ? 100 : _progress.GetValueOrDefault((long)row["job_id"]!);
            rows.Add(row);
        }

        return rows;
    }
}
