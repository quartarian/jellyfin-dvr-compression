using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.DvrCompression;

public class ReplacementTests
{
    [Theory]
    [InlineData("/DVR/show.ts", "/DVR/show.ts")]
    [InlineData("O'Brien.ts", @"O\\\'Brien.ts")]
    [InlineData(@"a:b\c", @"a\\:b\\\\c")]
    [InlineData("a [x],y;z", @"a\\\ \[x\]\,y\;z")]
    public void MovieEscapesBothParsers(string path, string expected) =>
        Assert.Equal(expected, Captions.Escape(path));

    [Fact]
    public void OnlyUnchangedVerifiedDvrSourceCanBeRemoved()
    {
        var original = new Source("/recordings/episode.ts", 1024, 123);
        string? Refuse(Source? current, bool enabled = true, bool passed = true, bool busy = false,
            bool inDvr = true, string hash = "initial", bool conflict = false) =>
            Replacement.Refusal(enabled, passed, busy, inDvr, original, current, "initial", hash, conflict);
        Assert.Null(Refuse(original));
        Assert.NotNull(Refuse(null));
        Assert.NotNull(Refuse(original, enabled: false));
        Assert.NotNull(Refuse(original, passed: false));
        Assert.NotNull(Refuse(original, busy: true));
        Assert.NotNull(Refuse(original, inDvr: false));
        Assert.NotNull(Refuse(original, conflict: true));
        Assert.NotNull(Refuse(original, hash: "rewritten"));
        Assert.NotNull(Refuse(original with { Mtime = 124 }));
        Assert.NotNull(Refuse(original with { Size = 1025 }));
        Assert.NotNull(Refuse(original with { Path = "other.ts" }));
    }

    [Fact]
    public void CaptionsRequireAnAdditionalSubRipStream()
    {
        var source = new Probe(30, "mpeg2video", "tt", [], ClosedCaptions: true, Subtitles: 1, SubRip: 1);
        var output = source with { Frames = 600, Video = "hevc", ClosedCaptions = false };
        Assert.False(Verification.Compare(source, output).Passed);
        Assert.False(Verification.Compare(source, output, true).Passed);
        Assert.False(Verification.Compare(source, output with { Subtitles = 2 }, true).Passed);
        Assert.True(Verification.Compare(source, output with { Subtitles = 2, SubRip = 2 }, true).Passed);
        Assert.True(Verification.Compare(source, output with { ClosedCaptions = true }).Passed);
    }

    private static object? Sql(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static SqliteConnection Health()
    {
        var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "HealthV4.sql")) + """
            INSERT INTO recordings VALUES('old','a.ts',100,'2026-01-01','dvr');
            INSERT INTO scans VALUES('old','decode','{}'),('old','transport','{}');
            INSERT INTO damage VALUES('old',1,2,3,4,5);
            INSERT INTO captures(capture_id,timer_id,path,started_at,status,item_id,size)
                VALUES(7,'timer','a.ts','2026-01-01','completed','old',100);
            INSERT INTO samples(capture_id,t,state) VALUES(7,1,2);
            INSERT INTO jobs(item_id,path,size,kind,priority,status,created_at,updated_at)
                VALUES('old','a.ts',100,'decode',1,'done','2026-01-01','2026-01-01');
            """;
        cmd.ExecuteNonQuery();
        return db;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void HealthFollowsNewItemWithoutCascadingEvidenceAway(int version)
    {
        using var db = Health();
        Sql(db, $"PRAGMA user_version={version}");
        HealthHandoff.Transfer(db, "old", "a.ts", "new", "a.mkv", 42);
        Assert.Equal((long)version, Sql(db, "PRAGMA user_version"));
        Assert.Null(Sql(db, "PRAGMA foreign_key_check"));
        Assert.Equal(1L, Sql(db, "PRAGMA foreign_keys"));
        Assert.Equal(1L, Sql(db, "SELECT count(*) FROM recordings"));
        Assert.Equal("dvr", Sql(db, "SELECT date_source FROM recordings WHERE item_id='new' AND path='a.mkv' AND size=42"));
        Assert.Equal(2L, Sql(db, "SELECT count(*) FROM scans WHERE item_id='new'"));
        Assert.Equal(5L, Sql(db, "SELECT warnings FROM damage WHERE item_id='new'"));
        Assert.Equal(2L, Sql(db, "SELECT state FROM samples JOIN captures USING(capture_id) WHERE item_id='new' AND path='a.mkv' AND size=42"));
        Assert.Equal("done", Sql(db, "SELECT status FROM jobs WHERE item_id='new' AND path='a.mkv' AND size=42"));
    }

    [Fact]
    public void HealthCollisionRollsBackEvenAfterMovingChildren()
    {
        using var db = Health();
        Sql(db, "INSERT INTO captures(timer_id,path,started_at,status) VALUES('timer','a.mkv','today','completed')");
        Assert.Throws<SqliteException>(() => HealthHandoff.Transfer(db, "old", "a.ts", "new", "a.mkv", 42));
        Assert.Equal("old", Sql(db, "SELECT item_id FROM recordings"));
        Assert.Equal("old", Sql(db, "SELECT item_id FROM jobs"));
        Assert.Equal(2L, Sql(db, "SELECT count(*) FROM scans WHERE item_id='old'"));
        Assert.Equal("old", Sql(db, "SELECT item_id FROM damage"));
    }

    [Theory]
    [InlineData("PRAGMA user_version=3", "v3")]
    [InlineData("ALTER TABLE jobs RENAME COLUMN updated_at TO modified_at", "jobs.updated_at")]
    [InlineData("DROP TABLE damage", "table damage")]
    public void IncompatibleHealthSchemaIsNotModified(string change, string reason)
    {
        using var db = Health();
        Sql(db, "PRAGMA user_version=5");
        Sql(db, change);
        var error = Assert.Throws<InvalidDataException>(() => HealthHandoff.Transfer(db, "old", "a.ts", "new", "a.mkv", 42));
        Assert.Contains(reason, error.Message);
        Assert.Equal("a.ts", Sql(db, "SELECT path FROM recordings"));
        Assert.Equal("old", Sql(db, "SELECT item_id FROM captures"));
    }

    [Fact]
    public void OnlyCompletedReplacementsContributeToLifetimeSavings()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var jobs = new Jobs(Path.Combine(dir.FullName, "jobs.db"));
            jobs.Initialize();
            foreach (var state in new[] { "replaced", "replace_failed", "staged", "replacing" })
            {
                jobs.Enqueue(new Source(state + ".ts", 200, 1), null);
                var id = Assert.Single(jobs.Pending()).Id;
                Assert.True(jobs.TryClaim(id, "local", DateTime.MinValue));
                jobs.Move(id, "encoding");
                jobs.Move(id, "verifying");
                jobs.Move(id, "staged", bytes: 50);
                if (state == "staged") continue;
                jobs.Move(id, "replacing");
                if (state != "replacing") jobs.Move(id, state);
            }
            jobs.Recover();
            Assert.Empty(jobs.Pending());
            Assert.Equal(150L, jobs.SavedBytes());
            Assert.Equal(2, jobs.Recent().Count(j => j["state"] is "replace_failed"));
        }
        finally { dir.Delete(true); }
    }
}
