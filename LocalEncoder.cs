using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed class LocalEncoder(IMediaEncoder encoder, int threads)
{
    private readonly string _count = threads.ToString(CultureInfo.InvariantCulture);

    public async Task<Probe> ProbeAsync(string path, CancellationToken ct)
    {
        // FFprobe 8.1 emits closed_captions only during frame analysis. Bound it to
        // the opening packets; full caption extraction and packet spans are separate.
        var result = await Run(encoder.ProbePath, ["-v", "error", "-analyze_frames", "-read_intervals", "%+#128",
            "-threads", _count, "-show_entries",
            "format=duration:stream=index,codec_type,codec_name,field_order,closed_captions,r_frame_rate,avg_frame_rate",
            "-of", "json", path], ct);
        using var json = JsonDocument.Parse(result.Text);
        var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.First(s => s.GetProperty("codec_type").GetString() == "video");
        double Rate(string field) => video.TryGetProperty(field, out var value) ? Probe.Rate(value.GetString()) : 0;
        var rate = Rate("r_frame_rate");
        if (rate == 0) rate = Rate("avg_frame_rate");
        var audio = streams.Where(s => s.GetProperty("codec_type").GetString() == "audio")
            .Select(s => s.GetProperty("codec_name").GetString()!).ToArray();
        var duration = double.Parse(json.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
            CultureInfo.InvariantCulture);
        if (!double.IsFinite(duration) || duration <= 0) throw new InvalidDataException("Missing or invalid duration");
        // Match the encoder's mapping order, independent of the source PID order.
        var copied = streams.Where(s => s.GetProperty("codec_type").GetString() == "audio")
            .Concat(streams.Where(s => s.GetProperty("codec_type").GetString() == "subtitle")).ToArray();
        var packets = copied.ToDictionary(s => s.GetProperty("index").GetInt32(), _ => new PacketSpan());
        var picture = new PacketSpan();
        packets.Add(video.GetProperty("index").GetInt32(), picture);
        // Matroska stream.duration is frequently absent. Long audio can mask
        // truncated video, so measure the picture timeline in the same pass.
        await Run(encoder.ProbePath, ["-v", "error", "-show_packets", "-show_entries",
            "packet=stream_index,pts_time,duration_time:packet_side_data=", "-of", "csv=p=0", path], ct,
            packet: line =>
            {
                var fields = line.Split(',', 4);
                if (fields.Length >= 3 && int.TryParse(fields[0], out var index) &&
                    packets.TryGetValue(index, out var span)) span.Add(fields[1], fields[2]);
            });
        var videoDuration = picture.Track("video").Duration;
        if (videoDuration == null || !double.IsFinite(videoDuration.Value))
            throw new InvalidDataException("Cannot verify video packet duration");
        return new(duration, video.GetProperty("codec_name").GetString()!,
            video.TryGetProperty("field_order", out var field) ? field.GetString() : null, audio, rate,
            ClosedCaptions: video.TryGetProperty("closed_captions", out var cc) && cc.GetInt32() == 1,
            Subtitles: streams.Count(s => s.GetProperty("codec_type").GetString() == "subtitle"),
            SubRip: streams.Count(s => s.TryGetProperty("codec_name", out var codec) && codec.GetString() == "subrip"),
            Tracks: copied.Select(s => packets[s.GetProperty("index").GetInt32()].Track(s.GetProperty("codec_name").GetString()!)).ToArray(),
            VideoDuration: videoDuration);
    }

    private sealed class PacketSpan
    {
        private long _packets;
        private double _start = double.PositiveInfinity, _end = double.NegativeInfinity;

        public void Add(string timestamp, string length)
        {
            _packets++;
            if (!double.TryParse(timestamp, CultureInfo.InvariantCulture, out var pts)) return;
            double.TryParse(length, CultureInfo.InvariantCulture, out var duration);
            _start = Math.Min(_start, pts);
            _end = Math.Max(_end, pts + duration);
        }

        public CopiedTrack Track(string codec) => new(codec, _packets, _end > _start ? _end - _start : null);
    }

    public async Task<Idet[]> Sample(string path, double duration, CancellationToken ct)
    {
        var samples = new Idet[4];
        for (var i = 0; i < samples.Length; ++i)
        {
            var offset = Math.Max(0, duration - 60) * i / (samples.Length - 1);
            // Capture every summary as stderr is drained, before Run trims its diagnostic tail.
            var summaries = new StringBuilder();
            await Run(encoder.EncoderPath, ["-nostdin", "-hide_banner", "-nostats",
                "-threads", _count, "-filter_threads", _count, "-ss", offset.ToString("F3", CultureInfo.InvariantCulture),
                "-i", path, "-t", "60", "-map", "0:v:0", "-vf", "idet", "-progress", "pipe:1", "-f", "null", "-"], ct,
                diagnostic: line =>
                {
                    if (line.Contains("Repeated Fields:", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Multi frame detection:", StringComparison.OrdinalIgnoreCase))
                        summaries.AppendLine(line);
                });
            samples[i] = Idet.Parse(summaries.ToString());
        }
        return samples;
    }

    public Task Encode(string path, string output, Cadence cadence, Action<string> report, CancellationToken ct, bool embedCaptions) =>
        Run(encoder.EncoderPath, EncoderArguments.Build(path, output, cadence, threads, embedCaptions: embedCaptions), ct, report);

    public async Task<bool> ExtractCaptions(string path, string srt, CancellationToken ct)
    {
        // The probe only sees the beginning of the program. Scan through late-starting
        // captions too. The null video output gives the stall watchdog frame progress.
        string graph = $"movie=filename={Captions.Escape(path)}:dec_threads={_count},setpts=PTS-STARTPTS[out0+subcc]";
        await Run(encoder.EncoderPath, ["-nostdin", "-hide_banner", "-nostats", "-n", "-progress", "pipe:1",
            "-f", "lavfi", "-i", graph, "-map", "0:v:0", "-f", "null", "-",
            "-map", "0:s:0", "-c:s", "srt", "-f", "srt", srt], ct);
        return new FileInfo(srt).Length > 0;
    }

    public Task Remux(string input, string output, string? srt, CancellationToken ct)
    {
        List<string> args = ["-nostdin", "-hide_banner", "-nostats", "-n", "-i", input];
        if (srt != null) args.AddRange(["-f", "srt", "-i", srt]);
        args.AddRange(["-map", "0"]);
        if (srt != null) args.AddRange(["-map", "1:s:0"]);
        args.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-c", "copy",
            "-progress", "pipe:1", "-f", "matroska", output]);
        return Run(encoder.EncoderPath, args, ct);
    }

    public async Task<int> AudioWarnings(string path, CancellationToken ct)
    {
        int warnings = 0;
        try
        {
            await Run(encoder.EncoderPath, ["-nostdin", "-v", "repeat+level+warning", "-nostats",
                "-threads", _count, "-vn", "-sn", "-err_detect", "crccheck", "-i", path, "-map", "0:a",
                "-progress", "pipe:1", "-f", "null", "-"], ct,
                diagnostic: line =>
                {
                    if (line.Contains("[warning]") || line.Contains("[error]") || line.Contains("[fatal]")) warnings++;
                });
        }
        catch (InvalidDataException)
        {
            // Even a non-zero decoder exit is advisory for copied audio.
            warnings = Math.Max(1, warnings);
        }
        return warnings;
    }

    public async Task<long> DecodeVideo(string path, CancellationToken ct) =>
        (await Run(encoder.EncoderPath, DecodeArguments.Video(path, threads), ct)).Frames;

    private static async Task<(string Text, long Frames)> Run(
        string executable, IEnumerable<string> arguments, CancellationToken ct, Action<string>? report = null,
        Action<string>? diagnostic = null, Action<string>? packet = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Failed to launch " + executable);
        var timeout = TimeSpan.FromMinutes(10);
        using var stall = new CancellationTokenSource(timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, stall.Token);
        long frames = 0;
        long audioTime = 0;
        bool filterFailure = false;

        async Task<string> Drain(StreamReader reader, bool stdout)
        {
            var tail = new StringBuilder();
            while (await reader.ReadLineAsync() is { } line)
            {
                if (stdout && packet != null)
                {
                    packet(line);
                    stall.CancelAfter(timeout);
                    continue;
                }
                if (!stdout) diagnostic?.Invoke(line);
                if (!stdout && line.Contains(EncoderError.FilterFailure, StringComparison.OrdinalIgnoreCase)) filterFailure = true;
                if (stdout && diagnostic != null && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(12), out var time) && time > audioTime)
                {
                    audioTime = time;
                    stall.CancelAfter(timeout);
                }
                if (stdout) report?.Invoke(line);
                // FFmpeg repeats progress reports even when stuck on the same frame.
                if (stdout && line.StartsWith("frame=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(6), out var frame) && frame > frames)
                {
                    frames = frame;
                    stall.CancelAfter(timeout);
                }
                tail.AppendLine(line);
                if (tail.Length > 131072) tail.Remove(0, 65536);
            }
            return tail.ToString();
        }

        var stdout = Drain(process.StandardOutput, true);
        var stderr = Drain(process.StandardError, false);
        try
        {
            if (!process.HasExited) process.PriorityClass = ProcessPriorityClass.Idle;
            await process.WaitForExitAsync(stop.Token);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // A short probe can exit between HasExited and setting priority.
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await Task.WhenAll(stdout, stderr);
            ct.ThrowIfCancellationRequested();
            if (stall.IsCancellationRequested) throw new TimeoutException($"{executable} stalled for {timeout}");
        }

        var log = await stderr;
        if (filterFailure) throw new InvalidDataException(EncoderError.Exit(process.ExitCode, true));
        if (process.ExitCode != 0)
            throw new InvalidDataException($"{executable} exited {process.ExitCode}: {log[Math.Max(0, log.Length - 2048)..]}");
        return (await stdout, frames);
    }
}
