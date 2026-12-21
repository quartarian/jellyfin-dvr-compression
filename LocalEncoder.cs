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
        var result = await Run(encoder.ProbePath, ["-v", "error", "-show_entries",
            "format=duration:stream=codec_type,codec_name,field_order,closed_captions", "-of", "json", path], ct);
        using var json = JsonDocument.Parse(result.Text);
        var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.First(s => s.GetProperty("codec_type").GetString() == "video");
        var audio = streams.Where(s => s.GetProperty("codec_type").GetString() == "audio")
            .Select(s => s.GetProperty("codec_name").GetString()!).ToArray();
        var duration = double.Parse(json.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
            CultureInfo.InvariantCulture);
        if (!double.IsFinite(duration) || duration <= 0) throw new InvalidDataException("Missing or invalid duration");
        return new(duration, video.GetProperty("codec_name").GetString()!,
            video.TryGetProperty("field_order", out var field) ? field.GetString() : null, audio,
            ClosedCaptions: video.TryGetProperty("closed_captions", out var cc) && cc.GetInt32() == 1,
            Subtitles: streams.Count(s => s.GetProperty("codec_type").GetString() == "subtitle"),
            SubRip: streams.Count(s => s.TryGetProperty("codec_name", out var codec) && codec.GetString() == "subrip"));
    }

    public async Task<Idet[]> Sample(string path, double duration, CancellationToken ct)
    {
        var samples = new Idet[4];
        for (var i = 0; i < samples.Length; ++i)
        {
            var offset = Math.Max(0, duration - 60) * i / (samples.Length - 1);
            var result = await Run(encoder.EncoderPath, ["-nostdin", "-hide_banner", "-nostats",
                "-threads", _count, "-filter_threads", _count, "-ss", offset.ToString("F3", CultureInfo.InvariantCulture),
                "-i", path, "-t", "60", "-map", "0:v:0", "-vf", "idet", "-progress", "pipe:1", "-f", "null", "-"], ct);
            samples[i] = Idet.Parse(result.Log);
        }
        return samples;
    }

    public Task Encode(string path, string output, Cadence cadence, Action<string> report, CancellationToken ct) =>
        Run(encoder.EncoderPath, EncoderArguments.Build(path, output, cadence, threads), ct, report);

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

    public async Task<Probe> CheckOutput(string path, CancellationToken ct)
    {
        var probe = await ProbeAsync(path, ct);
        // Matroska usually lacks nb_frames. Count actual frames during the full decode check.
        var result = await Run(encoder.EncoderPath, ["-nostdin", "-v", "error", "-nostats", "-xerror",
            "-threads", _count, "-filter_threads", _count, "-i", path, "-map", "0:v:0", "-map", "0:a?",
            "-progress", "pipe:1", "-f", "null", "-"], ct);
        return probe with { Frames = result.Frames };
    }

    private static async Task<(string Text, string Log, long Frames)> Run(
        string executable, IEnumerable<string> arguments, CancellationToken ct, Action<string>? report = null)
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

        async Task<string> Drain(StreamReader reader, bool stdout)
        {
            var tail = new StringBuilder();
            while (await reader.ReadLineAsync() is { } line)
            {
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
        if (process.ExitCode != 0)
            throw new InvalidDataException($"{executable} exited {process.ExitCode}: {log[Math.Max(0, log.Length - 2048)..]}");
        return (await stdout, log, frames);
    }
}
