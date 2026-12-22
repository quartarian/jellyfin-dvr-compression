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
        Assert.Equal(new Idet(120, 40, 40, 160, 10, 20, 10), Idet.Parse(log + "\n" + log));
        Assert.Throws<InvalidDataException>(() => Idet.Parse("No frames"));
    }

    [Fact]
    public void JellyfinFfmpeg713EmptyFirstInstanceDoesNotHideProgressiveVideo()
    {
        const string log = """
            [Parsed_idet_0 @ 0x7d61c0a81a00] Repeated Fields: Neither:     0 Top:     0 Bottom:     0
            [Parsed_idet_0 @ 0x7d61c0a81a00] Single frame detection: TFF:     0 BFF:     0 Progressive:     0 Undetermined:     0
            [Parsed_idet_0 @ 0x7d61c0a81a00] Multi frame detection: TFF:     0 BFF:     0 Progressive:     0 Undetermined:     0
            [Parsed_idet_0 @ 0x7d61bce0f0c0] Repeated Fields: Neither:  1791 Top:     0 Bottom:     0
            [Parsed_idet_0 @ 0x7d61bce0f0c0] Single frame detection: TFF:     0 BFF:     0 Progressive:   853 Undetermined:   938
            [Parsed_idet_0 @ 0x7d61bce0f0c0] Multi frame detection: TFF:     0 BFF:     0 Progressive:  1785 Undetermined:     6
            """;
        var sample = Idet.Parse(log);
        Assert.Equal(new Idet(1791, 0, 0, 0, 0, 1785, 6), sample);
        Assert.Equal(Cadence.Progressive, Idet.Decide(null, [sample]));
        Assert.Equal(Cadence.Progressive, Idet.Decide("tt", [sample, sample, sample, sample]));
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
        Assert.Equal("1", Value("-a53cc"));
        Assert.DoesNotContain("-reinit_filter", args);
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
    public void DamagedCaptionRetryKeepsTracksAndRejectsShortPictureBehindFullLengthAudio()
    {
        var args = EncoderArguments.Build("pipe:0", "pipe:1", Cadence.Mixed, 2, embedCaptions: false);
        Assert.Equal("0", args[args.IndexOf("-a53cc") + 1]);
        Assert.DoesNotContain("-reinit_filter", args);
        var audio = new CopiedTrack("ac3", 1000, 120);
        var source = new Probe(120, "mpeg2video", "tt", ["ac3"], 30, ClosedCaptions: true,
            Tracks: [audio], VideoDuration: 120);
        var output = source with { Video = "hevc", Frames = 7000, ClosedCaptions = false,
            Tracks = [audio, new("subrip", 4, 80)], Subtitles = 1, SubRip = 1, AudioDecodeWarnings = 12 };
        Assert.True(Verification.Compare(source, output, true).Passed);
        Assert.False(Verification.Compare(source, output with { VideoDuration = 60 }, true).Passed);
        Assert.False(Verification.Compare(source, output with { Duration = 60 }, true).Passed);
        Assert.False(Verification.Compare(source, output with { Tracks = [audio] }, true).Passed);
        Assert.False(Verification.Compare(source, output with { Audio = [] }, true).Passed);
        Assert.False(Verification.Compare(source, output with { Tracks = [audio], Subtitles = 0, SubRip = 0 }).Passed);
    }

    [Theory]
    [InlineData("Progressive", 104000)]
    [InlineData("InterlacedVideo", 208000)]
    [InlineData("Mixed", 208000)]
    [InlineData("Telecine", 83200)]
    public void FullTimelineCannotHideFrameLoss(string mode, int expected)
    {
        var cadence = Enum.Parse<Cadence>(mode);
        var rate = Probe.Rate("30000/1001");
        Assert.Equal(29.97003, rate, 5);
        var duration = 104000 / rate;
        var source = new Probe(duration, "mpeg2video", "tt", ["ac3"], rate, VideoDuration: duration);
        var output = source with { Video = "hevc", Frames = (long)(expected * .95) };
        Assert.Equal((double)expected, source.ExpectedFrames(cadence), 4);
        Assert.True(Verification.Compare(source, output, cadence: cadence).Passed);
        var lost = output with { Frames = 74031L * expected / 104000, FrameRate = 20 };
        Assert.Contains("Too few decoded frames", Assert.Single(Verification.Compare(source, lost, cadence: cadence).Reasons));
        Assert.False(Verification.Compare(source with { FrameRate = Probe.Rate("0/0") }, output, cadence: cadence).Passed);
    }

    [Fact]
    public void VerificationChecksDurationAndTracks()
    {
        var source = new Probe(100, "mpeg2video", "tt", ["ac3", "aac"], 30);
        var good = source with { Duration = 101, Video = "hevc", Frames = 6000 };
        Assert.True(Verification.Compare(source, good).Passed);
        Assert.False(Verification.Compare(source, good with { Duration = 101.01 }).Passed);
        Assert.True(Verification.Compare(source with { Duration = 1000 }, good with { Duration = 995, Frames = 30000 }).Passed);
        Assert.False(Verification.Compare(source, good with { Audio = ["ac3", "ac3"] }).Passed);
        var bad = good with { Video = "h264", Frames = 0, Duration = double.NaN, Audio = ["aac"] };
        Assert.Equal(4, Verification.Compare(source, bad).Reasons.Count);
    }

    [Fact]
    public void CopiedAudioDamageIsAdvisoryButVideoDecodeFailureIsFatal()
    {
        var audio = new CopiedTrack("ac3", 940, 30);
        var source = new Probe(30, "mpeg2video", "tt", ["ac3"], 30, Tracks: [audio]);
        var output = source with { Video = "hevc", Frames = 1800, AudioDecodeWarnings = 3 };
        Assert.True(Verification.Compare(source, output).Passed);
        Assert.False(Verification.Compare(source, output with { VideoDecodeError = "corrupt HEVC frame" }).Passed);
        Assert.False(Verification.Compare(source, output with { Tracks = [audio with { Packets = 0 }] }).Passed);
        Assert.False(Verification.Compare(source, output with { Tracks = [audio with { Duration = 25 }] }).Passed);
    }

    [Fact]
    public void SparseSubtitleTracksRetainTheirOwnCodecAndTimeline()
    {
        var subtitle = new CopiedTrack("dvb_subtitle", 20, 12);
        var input = new Probe(90, "mpeg2video", "tt", [], 30, Subtitles: 1, Tracks: [subtitle]);
        var output = input with { Video = "hevc", Frames = 5400 };
        Assert.True(Verification.Compare(input, output).Passed);
        Assert.False(Verification.Compare(input, output with { Tracks = [subtitle with { Codec = "ass" }] }).Passed);
        Assert.False(Verification.Compare(input, output with { Tracks = [subtitle with { Duration = 5 }] }).Passed);
    }

    [Theory]
    [InlineData("pipe:0", "pipe:2")]
    [InlineData("/recording.mkv", "pipe:1")]
    public void StrictDecodeOnlyMapsVideo(string input, string progress)
    {
        var args = DecodeArguments.Video(input, 2);
        Assert.Contains("-xerror", args);
        Assert.Equal("passthrough", args[Array.IndexOf(args, "-fps_mode") + 1]);
        Assert.Equal(new[] { "0:v:0" }, args.Select((arg, index) => (arg, index))
            .Where(pair => pair.arg == "-map").Select(pair => args[pair.index + 1]));
        Assert.Equal(progress, args[Array.IndexOf(args, "-progress") + 1]);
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
            Assert.True(jobs.TryClaim(id, "local", DateTime.UnixEpoch));
            jobs.Recover();
            Assert.Single(jobs.Pending());
            Assert.True(jobs.TryClaim(id, "local", DateTime.UnixEpoch));
            jobs.Move(id, "encoding", cadence: Cadence.Mixed, decision: "{}");
            jobs.Move(id, "verifying");
            jobs.Move(id, "staged", output: ".recording.compressed.mkv", bytes: 70);
            jobs.Recover();
            Assert.Empty(jobs.Pending());
            Assert.Contains(source, jobs.AlreadyHandled());
            var row = Assert.Single(jobs.Recent());
            Assert.Equal(1L, row["attempts"]);
            Assert.Equal("Mixed", row["cadence"]);
            using var db = new SqliteConnection($"Data Source={file};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            Assert.Equal(3L, cmd.ExecuteScalar());
            cmd.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", cmd.ExecuteScalar());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Noisy720pIsNeverDeinterlaced()
    {
        // Real samples from a clean 720p59.94 broadcast; the first is under the 95% progressive threshold.
        Idet[] samples = [new(3538, 0, 0, 0, 0, 3006, 532), new(3597, 0, 0, 0, 71, 3526, 0),
            new(3559, 0, 0, 0, 0, 3512, 47), new(3575, 0, 0, 0, 0, 3573, 2)];
        Assert.Equal(Cadence.Mixed, Idet.Decide("progressive", samples));
        Assert.Equal(Cadence.Progressive, Idet.Decide("progressive", samples, 60000d / 1001));
        Assert.Equal(Cadence.Mixed, Idet.Decide("tt", samples, 30000d / 1001));
    }
}
