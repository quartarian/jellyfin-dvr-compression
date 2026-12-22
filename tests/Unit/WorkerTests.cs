using Xunit;

namespace Jellyfin.Plugin.DvrCompression;

public class WorkerTests
{
    [Fact]
    public async Task BusyFallbackWaitsThenRestartsOnlyTheLocalDecoder()
    {
        var activity = new Queue<bool>([true, false, true, true, false]);
        var starts = new List<int>();
        async Task<long> Decode(CancellationToken ct)
        {
            starts.Add(activity.Count);
            if (starts.Count == 1) await Task.Delay(Timeout.Infinite, ct);
            return 150;
        }
        using var job = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frames = await IdleDecode.Run(Decode, _ => Task.FromResult(activity.Dequeue()), job.Token, 1);
        Assert.Equal(150L, frames);
        Assert.Equal(new[] { 3, 0 }, starts);
        Assert.False(job.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void BusyOnlySparesRemoteJobsThatReachedEncoding(bool remote, bool reachedEncoding, bool cancel)
    {
        var slot = new Assignment(remote ? new Worker { Name = "z13" } : null);
        Assert.Equal(cancel, slot.CancelWhenBusy(reachedEncoding));
    }

    [Fact]
    public void ExecPreservesLiteralArguments()
    {
        var command = WorkerProtocol.Command("/opt/It's FFmpeg/bin/ffmpeg",
            ["", "a 'quoted' path", "; $(touch bad) | `id`", "a\nb", "0:a?", "\\\"$HOME"]);
        Assert.Equal("exec '/opt/It'\\''s FFmpeg/bin/ffmpeg' '' 'a '\\''quoted'\\'' path' " +
                     "'; $(touch bad) | `id`' 'a\nb' '0:a?' '\\\"$HOME'", command);
        Assert.Throws<ArgumentException>(() => WorkerProtocol.Command("ffmpeg", ["a\0b"]));
        Assert.Throws<ArgumentException>(() => WorkerProtocol.Command("-c", ["run"]));
    }

    [Fact]
    public void PinsAreRequiredAndCaseSensitive()
    {
        var pin = "SHA256:" + new string('A', 43);
        Assert.True(WorkerProtocol.Trusted(pin, pin));
        Assert.False(WorkerProtocol.Trusted(null, pin));
        Assert.False(WorkerProtocol.Trusted("", pin));
        Assert.False(WorkerProtocol.Trusted(pin, pin[..^1] + "a"));
        Assert.False(WorkerProtocol.Trusted("SHA256:", "SHA256:"));
    }

    [Theory]
    [InlineData("out_time_us=25000000", 25)]
    [InlineData("out_time_us=-1", 0)]
    [InlineData("out_time_us=100000000", 99)]
    [InlineData("out_time_us=N/A", null)]
    [InlineData("out_time_ms=25000000", null)]
    [InlineData("frame=42", null)]
    public void ProgressUsesMicroseconds(string line, int? expected) =>
        Assert.Equal(expected, WorkerProtocol.Progress(line, 100));

    [Fact]
    public void PreferenceCapacityAndContinuousOutage()
    {
        var first = new Worker { Name = "z", Enabled = true };
        var second = new Worker { Name = "a", Enabled = true };
        Worker[] workers = [first, new() { Name = "disabled" }, second];
        var clock = DateTimeOffset.UnixEpoch;
        var busy = new HashSet<string>();
        var policy = new WorkerPolicy();
        string[] Slots(bool online) => policy.Available(workers, _ => online, busy, clock, 12)
            .Select(slot => slot.Name).ToArray();
        Assert.Equal(new[] { "z", "a" }, Slots(true));
        busy.Add("z");
        Assert.Equal("a", Assert.Single(Slots(true)));
        busy.Add("a");
        Assert.Empty(Slots(true));
        busy.Clear();
        Assert.Empty(Slots(false));
        clock = clock.AddHours(11);
        Assert.Empty(Slots(false));
        Assert.NotEmpty(Slots(true));
        Assert.Empty(Slots(false));
        clock = clock.AddHours(1);
        Assert.Empty(Slots(false));
        clock = clock.AddHours(11);
        Assert.Equal("local", Assert.Single(Slots(false)));
        busy.Add("local");
        Assert.Empty(Slots(false));
        busy.Clear();
        Assert.Equal("local", Assert.Single(policy.Available([], _ => false, busy, clock, 12)).Name);
    }

    [Fact]
    public void SlotsRespectWorkerOrderCapacityAndPerJobThreads()
    {
        var worker = new Worker { Enabled = true, Name = "z13", MaxJobs = 3, Threads = 24 };
        var other = new Worker { Enabled = true, Name = "other" };
        var busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Z13#2" };
        var policy = new WorkerPolicy();
        var slots = policy.Available([worker, other], _ => true, busy, DateTimeOffset.UnixEpoch, 0).ToList();
        Assert.Equal(new[] { "z13#1", "z13#3", "other" }, slots.Select(s => s.Name));
        Assert.All(slots.Take(2), s => Assert.Equal(24, s.Remote!.Threads));
        Assert.Equal(1, other.MaxJobs);
        Assert.Equal(8, (worker with { MaxJobs = 100 }).MaxJobs);
        Assert.Equal(1, (worker with { MaxJobs = 0 }).MaxJobs);
    }

    [Fact]
    public void FullWorkerDoesNotTriggerFallbackAndOutageOffersOnlyOneLocalSlot()
    {
        var worker = new Worker { Enabled = true, Name = "z13", MaxJobs = 2 };
        var busy = new HashSet<string> { "z13#1", "z13#2" };
        var policy = new WorkerPolicy();
        var clock = DateTimeOffset.UnixEpoch;
        IEnumerable<Assignment> Slots(bool online) => policy.Available([worker], _ => online, busy, clock, 1);
        Assert.Empty(Slots(true));
        clock = clock.AddHours(2);
        Assert.Empty(Slots(true));
        Assert.Empty(Slots(false));
        busy.Clear();
        clock = clock.AddHours(1);
        Assert.Equal("local", Assert.Single(Slots(false)).Name);
        busy.Add("local");
        Assert.Empty(Slots(false));
        Assert.Equal(new[] { "z13#1", "z13#2" }, Slots(true).Select(s => s.Name));
    }

    [Theory]
    [InlineData(null, "ABRT", true, "AbnormalExit")]
    [InlineData(null, "SEGV", false, "AbnormalExit")]
    [InlineData(null, null, true, "AbnormalExit")]
    [InlineData(null, null, false, "Transfer")]
    [InlineData(0, null, true, "Transfer")]
    [InlineData(222, null, true, "NonzeroExit")]
    [InlineData(218, null, false, "NonzeroExit")]
    public void ExitReportTakesPriorityOverFailedStdin(int? status, string? signal, bool closed, string expected)
    {
        Assert.Equal(expected, WorkerProtocol.Classify(status, signal, closed).ToString());
    }

    [Fact]
    public void InterruptedCaptionRetryKeepsModeAndRefundsOnlyUnfinishedAttempt()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var jobs = new Jobs(Path.Combine(dir.FullName, "test.db"));
            jobs.Initialize();
            jobs.Enqueue(new Source("bad.ts", 100, 1), null);
            var id = Assert.Single(jobs.Pending()).Id;
            Assert.True(jobs.TryClaim(id, "remote", DateTime.MinValue, out var retry));
            Assert.False(retry);
            jobs.Move(id, "encoding", decision: "{}");
            Assert.True(jobs.StartCaptionRetry(id));
            Assert.False(jobs.StartCaptionRetry(id));
            jobs.Move(id, "queued", "Worker unavailable");
            Assert.Equal(1L, Assert.Single(jobs.Recent())["attempts"]);
            Assert.True(jobs.TryClaim(id, "remote", DateTime.MinValue, out retry));
            Assert.True(retry);
            jobs.Move(id, "encoding");
            Assert.False(jobs.StartCaptionRetry(id));
            jobs.Move(id, "failed", "FFmpeg killed by ABRT");
            Assert.Equal(2L, Assert.Single(jobs.Recent())["attempts"]);
            Assert.True(jobs.Retry(id));
            Assert.True(jobs.TryClaim(id, "remote", DateTime.MinValue, out retry));
            Assert.False(retry);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void OnlyOwnTransferFailuresCountTowardThreeAttempts()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var jobs = new Jobs(Path.Combine(dir.FullName, "test.db"));
            jobs.Initialize();
            jobs.Enqueue(new Source("test.ts", 100, 1), null);
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var job = Assert.Single(jobs.Pending());
                foreach (var phase in new[] { "probing", "encoding", "verifying" })
                {
                    Assert.True(jobs.TryClaim(job.Id, "remote", DateTime.MinValue));
                    if (phase != "probing") jobs.Move(job.Id, "encoding");
                    if (phase == "verifying") jobs.Move(job.Id, "verifying");
                    jobs.Move(job.Id, "queued", phase == "probing" ? "Playback" : "Worker unavailable");
                    Assert.Equal(attempt - 1L, Assert.Single(jobs.Recent())["attempts"]);
                }
                Assert.True(jobs.TryClaim(job.Id, "remote", DateTime.MinValue));
                if (attempt > 1)
                {
                    jobs.Move(job.Id, "encoding");
                    jobs.Report(job.Id, 35);
                    Assert.Equal(35, Assert.Single(jobs.Recent())["progress"]);
                }
                if (attempt == 3) jobs.Move(job.Id, "verifying");
                jobs.TransferFailed(job.Id, "Connection lost");
            }
            Assert.Empty(jobs.Pending());
            var row = Assert.Single(jobs.Recent());
            Assert.Equal("remote", row["worker"]);
            Assert.Equal("failed", row["state"]);
            Assert.Equal("Connection lost", row["error"]);
            Assert.Equal(3L, row["attempts"]);
        }
        finally { dir.Delete(true); }
    }
}
