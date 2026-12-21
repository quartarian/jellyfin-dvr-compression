using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.DvrCompression;

public class CoreTests
{
    private static readonly Idet Film = new(60, 20, 20, 80, 5, 10, 5);
    private static readonly Idet Video = new(98, 1, 1, 90, 0, 10, 0);
    private static readonly Idet Progressive = new(100, 0, 0, 3, 1, 95, 1);

    [Fact]
    public void ParsesMultiFrameNotSingleFrame()
    {
        const string log = """
            [Parsed_idet_0 @ 0x5632] Repeated Fields: Neither:    60 Top:    20 Bottom:    20
            [Parsed_idet_0 @ 0x5632] Single frame detection: TFF: 55 BFF: 4 Progressive: 32 Undetermined: 9
            [Parsed_idet_0 @ 0x5632] Multi frame detection: TFF:    80 BFF:     5 Progressive:    10 Undetermined:     5
            """;
        Assert.Equal(Film, Idet.Parse(log));
        Assert.Throws<InvalidDataException>(() => Idet.Parse("No frames"));
    }

    [Fact]
    public void RequiresConsistentCadenceAndParity()
    {
        Assert.Equal(Cadence.Telecine, Idet.Decide("tt", [Film, Film, Film, Film]));
        Assert.Equal(Cadence.InterlacedVideo, Idet.Decide("tt", [Video, Video]));
        Assert.Equal(Cadence.Progressive, Idet.Decide(null, [Progressive, Progressive]));
        Assert.Equal(Cadence.Progressive, Idet.Decide("progressive", []));
        Assert.Equal(Cadence.Progressive, Idet.Decide("progressive", [Progressive with { Progressive = 87 }]));
        Assert.Equal(Cadence.Mixed, Idet.Decide("progressive", [Film, Video]));
        Assert.Equal(Cadence.Mixed, Idet.Decide(null, []));
        Assert.Equal(Cadence.Mixed, Idet.Decide("tt", [Film, Video, Film, Film]));
        Assert.Equal(Cadence.Mixed, Idet.Decide(null, [Video, Progressive]));
        Assert.Equal(Cadence.Mixed, Idet.Decide("tt", [Film, Film with { Tff = 0, Bff = 85 }]));
        Assert.Equal(Cadence.Mixed, Idet.Decide(null, [new(0, 0, 0, 0, 0, 0, 0)]));
        Assert.Equal(Cadence.Mixed, Idet.Decide(null, [Progressive with { Progressive = 94, Undetermined = 2 }]));
    }

    [Theory]
    [InlineData(29, "InterlacedVideo")]
    [InlineData(30, "Telecine")]
    [InlineData(50, "Telecine")]
    [InlineData(51, "Mixed")]
    public void RepeatedFieldBoundaries(int repeated, string expected)
    {
        var sample = new Idet(100 - repeated, repeated, 0, 0, 95, 3, 2);
        Assert.Equal(expected, Idet.Decide("bb", [sample, sample]).ToString());
    }

    [Theory]
    [InlineData("Progressive", null)]
    [InlineData("Mixed", "bwdif=mode=send_field:parity=auto:deint=all")]
    [InlineData("InterlacedVideo", "bwdif=mode=send_field:parity=auto:deint=all")]
    [InlineData("Telecine", "fieldmatch=order=auto:combmatch=full,bwdif=mode=send_frame:parity=auto:deint=interlaced,decimate")]
    public void Profile(string cadence, string? filter)
    {
        const string path = "/DVR/movie 'one'.ts";
        var args = EncoderArguments.Build(path, "/DVR/.movie one.partial.mkv", Enum.Parse<Cadence>(cadence), 3);
        string Value(string key) => args[args.IndexOf(key) + 1];
        Assert.Equal(path, Value("-i"));
        Assert.Equal(new[] { "0:v:0", "0:a?", "0:s?" }, args.Select((arg, i) => (arg, i))
            .Where(pair => pair.arg == "-map").Select(pair => args[pair.i + 1]));
        Assert.Equal("0", Value("-map_metadata"));
        Assert.Equal("0", Value("-map_chapters"));
        Assert.Equal("libx265", Value("-c:v"));
        Assert.Equal("medium", Value("-preset"));
        Assert.Equal("21", Value("-crf"));
        Assert.Equal("yuv420p", Value("-pix_fmt"));
        Assert.Equal("pools=3", Value("-x265-params"));
        Assert.Equal("copy", Value("-c:a"));
        Assert.Equal("copy", Value("-c:s"));
        Assert.Equal("4096", Value("-max_muxing_queue_size"));
        if (filter == null) Assert.DoesNotContain("-vf", args);
        else Assert.Equal(filter, Value("-vf"));
    }

    [Fact]
    public void PipeOutputDoesNotShareProgress()
    {
        var args = EncoderArguments.Build("pipe:0", "pipe:1", Cadence.Progressive, 2);
        Assert.Equal("pipe:0", args[args.IndexOf("-i") + 1]);
        Assert.Equal("pipe:2", args[args.IndexOf("-progress") + 1]);
        Assert.Equal(new[] { "-f", "matroska", "pipe:1" }, args.TakeLast(3));
    }

    [Fact]
    public void VerificationChecksDurationAndTracks()
    {
        var source = new Probe(100, "mpeg2video", "tt", ["ac3", "aac"]);
        var good = source with { Duration = 101, Video = "hevc", Frames = 6000 };
        Assert.True(Verification.Compare(source, good).Passed);
        Assert.False(Verification.Compare(source, good with { Duration = 101.01 }).Passed);
        Assert.True(Verification.Compare(source with { Duration = 1000 }, good with { Duration = 995 }).Passed);
        Assert.False(Verification.Compare(source, good with { Audio = ["ac3", "ac3"] }).Passed);
        var bad = good with { Video = "h264", Frames = 0, Duration = double.NaN, Audio = ["aac"] };
        Assert.Equal(4, Verification.Compare(source, bad).Reasons.Count);
    }

    [Fact]
    public void SchemaAndRecoveryPreserveCompletedJobs()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "jobs.db");
            var jobs = new Jobs(file);
            jobs.Initialize();
            var source = new Source("/recording.ts", 123, DateTime.UtcNow.Ticks);
            jobs.Enqueue(source, null);
            jobs.Initialize();
            jobs.Enqueue(source, null);
            var (id, _) = Assert.Single(jobs.Pending());
            Assert.Throws<InvalidOperationException>(() => jobs.Move(id, "staged"));
            jobs.Move(id, "probing");
            jobs.Recover();
            Assert.Single(jobs.Pending());
            jobs.Move(id, "probing");
            jobs.Move(id, "encoding", cadence: Cadence.Mixed, decision: "{}");
            jobs.Move(id, "verifying");
            jobs.Move(id, "staged", output: ".recording.compressed.mkv", bytes: 70);
            jobs.Recover();
            Assert.Empty(jobs.Pending());
            Assert.Contains(source, jobs.AlreadyHandled());
            var row = Assert.Single(jobs.Recent());
            Assert.Equal(2L, row["attempts"]);
            Assert.Equal("Mixed", row["cadence"]);
            using var db = new SqliteConnection($"Data Source={file};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, cmd.ExecuteScalar());
            cmd.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", cmd.ExecuteScalar());
        }
        finally { directory.Delete(true); }
    }
}
