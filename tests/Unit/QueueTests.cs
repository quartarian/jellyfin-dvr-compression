using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.DvrCompression;

public class QueueTests
{
    [Fact]
    public void FirstLaunchAnchorsInclusiveWindowAcrossRestarts()
    {
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var cutoff = RecordingWindow.Cutoff(null, now);
        Assert.Equal(now, cutoff);
        Assert.Equal(DateTimeKind.Utc, cutoff.Kind);
        Assert.Equal(cutoff, RecordingWindow.Cutoff(cutoff, now.AddDays(1)));
        Assert.False(RecordingWindow.Includes(now.AddTicks(-1), cutoff));
        Assert.True(RecordingWindow.Includes(now, cutoff));
        Assert.True(RecordingWindow.Includes(now.AddTicks(1), cutoff));
    }

    [Theory]
    [InlineData("""{"EndDate":"2026-12-21T06:59:59-05:00"}""", false)]
    [InlineData("""{"EndDate":"2026-12-21T12:00:00"}""", true)]
    [InlineData("""{"EndDate":"2026-12-21T12:00:01Z"}""", true)]
    public void TimerOverridesFreshMtime(string json, bool expected)
    {
        using var timer = JsonDocument.Parse(json);
        var cutoff = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var end = RecordingWindow.End(timer.RootElement, cutoff.AddDays(1).Ticks);
        Assert.Equal(DateTimeKind.Utc, end.Kind);
        Assert.Equal(expected, RecordingWindow.Includes(end, cutoff));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"EndDate":null}""")]
    [InlineData("""{"EndDate":"invalid"}""")]
    public void MissingEndUsesMtime(string json)
    {
        using var timer = JsonDocument.Parse(json);
        var end = RecordingWindow.End(timer.RootElement, DateTime.UnixEpoch.Ticks);
        Assert.Equal(DateTime.UnixEpoch, end);
        Assert.False(RecordingWindow.Includes(end, DateTime.UnixEpoch.AddSeconds(1)));
    }

    [Fact]
    public void QueueOrdersByTimerThenIdAndHonorsSkipAndRetry()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var jobs = new Jobs(Path.Combine(dir.FullName, "jobs.db"));
            jobs.Initialize();
            var old = new Source("old.ts", 1, DateTime.UnixEpoch.AddDays(5).Ticks);
            var first = new Source("first.ts", 1, DateTime.UnixEpoch.Ticks);
            var second = first with { Path = "second.ts" };
            var cutoff = DateTime.UnixEpoch.AddDays(1);
            jobs.Enqueue(old, null); // Queue from a previous version, initially ordered by mtime.
            jobs.Enqueue(first, null, cutoff);
            jobs.Enqueue(second, null, cutoff);
            jobs.Enqueue(old, null, DateTime.UnixEpoch);
            var queue = jobs.Pending();
            Assert.Equal(new[] { first, second, old }, queue.Select(job => job.Source));
            Assert.False(jobs.TryClaim(queue[2].Id, "local", cutoff));
            var id = queue[0].Id;
            Assert.True(jobs.Skip(id));
            Assert.False(jobs.TryClaim(id, "local", cutoff));
            Assert.Equal("Skipped by administrator", jobs.Recent().Single(r => (long)r["job_id"]! == id)["error"]);
            Assert.True(jobs.Retry(id));
            Assert.False(jobs.Retry(id));
            Assert.True(jobs.TryClaim(id, "local", cutoff));
            Assert.False(jobs.Skip(id));
            Assert.False(jobs.Retry(id));
            jobs.Move(id, "failed", "test");
            Assert.True(jobs.Retry(id));
            var row = jobs.Recent().Single(r => (long)r["job_id"]! == id);
            Assert.Equal("queued", row["state"]);
            Assert.Equal(0L, row["attempts"]);
            Assert.Null(row["error"]);
        }
        finally { dir.Delete(true); }
    }
}
