using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.DvrCompression;

internal enum Cadence { Progressive, InterlacedVideo, Telecine, Mixed }

internal sealed record Idet(int Neither, int Top, int Bottom, int Tff, int Bff, int Progressive, int Undetermined)
{
    public static Idet Parse(string log)
    {
        static int[] Counts(string log, string pattern)
        {
            // FFmpeg may initialize several idet instances, including an empty first one.
            var matches = Regex.Matches(log, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (matches.Count == 0) throw new InvalidDataException("Missing idet summary");
            var totals = new int[matches[0].Groups.Count - 1];
            foreach (Match match in matches)
            {
                for (int i = 0; i < totals.Length; i++)
                    totals[i] = checked(totals[i] + int.Parse(match.Groups[i + 1].Value, CultureInfo.InvariantCulture));
            }
            return totals;
        }

        var fields = Counts(log, @"Repeated Fields:\s*Neither:\s*(\d+)\s+Top:\s*(\d+)\s+Bottom:\s*(\d+)");
        var frames = Counts(log, @"Multi frame detection:\s*TFF:\s*(\d+)\s+BFF:\s*(\d+)\s+Progressive:\s*(\d+)\s+Undetermined:\s*(\d+)");
        return new(fields[0], fields[1], fields[2], frames[0], frames[1], frames[2], frames[3]);
    }

    private Cadence Classify()
    {
        double total = (double)Tff + Bff + Progressive + Undetermined;
        if (total == 0) return Cadence.Mixed;
        if (Progressive / total >= .95) return Cadence.Progressive;
        if (Math.Max(Tff, Bff) / total <= .5) return Cadence.Mixed;
        double repeated = (double)Top + Bottom;
        if (Neither + repeated == 0) return Cadence.Mixed;
        return (repeated / (Neither + repeated)) switch
        {
            >= .30 and <= .50 => Cadence.Telecine,
            < .30 => Cadence.InterlacedVideo,
            _ => Cadence.Mixed
        };
    }

    public static Cadence Decide(string? fieldOrder, IReadOnlyList<Idet> samples, double frameRate = 0)
    {
        bool progressive = string.Equals(fieldOrder, "progressive", StringComparison.OrdinalIgnoreCase);
        // Broadcast 720p is 50/60 full frames a second and cannot be interlaced. Damage or noise in
        // one idet sample must not send it through bwdif, which would double it to 120 fps.
        if (progressive && frameRate >= 48) return Cadence.Progressive;
        if (samples.Count == 0) return progressive ? Cadence.Progressive : Cadence.Mixed;
        var first = samples[0].Classify();
        foreach (var sample in samples)
        {
            if (sample.Classify() != first) return Cadence.Mixed;
            if ((first is Cadence.Telecine or Cadence.InterlacedVideo) &&
                (sample.Tff > sample.Bff) != (samples[0].Tff > samples[0].Bff)) return Cadence.Mixed;
        }

        return progressive ? Cadence.Progressive : first;
    }
}

internal static class EncoderArguments
{
    public const string CaptionWarning = "captions not embedded: damaged caption data";

    public static List<string> Build(string input, string output, Cadence cadence, int threads, string? progress = null,
        bool embedCaptions = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        var count = threads.ToString(CultureInfo.InvariantCulture);
        List<string> args = ["-nostdin", "-hide_banner", "-nostats", "-n", "-threads", count,
            "-filter_threads", count, "-i", input, "-map", "0:v:0", "-map", "0:a?", "-map", "0:s?",
            "-map_metadata", "0", "-map_chapters", "0"];
        // fieldmatch flags unmatched combed frames; repair only those, without doubling before decimation.
        string? filter = cadence switch
        {
            Cadence.Progressive => null,
            Cadence.Telecine => "fieldmatch=order=auto:combmatch=full,bwdif=mode=send_frame:parity=auto:deint=interlaced,decimate",
            _ => "bwdif=mode=send_field:parity=auto:deint=all"
        };
        if (filter != null) args.AddRange(["-vf", filter]);
        args.AddRange(["-c:v", "libx265", "-preset", "medium", "-crf", "21", "-pix_fmt", "yuv420p",
            "-x265-params", "pools=" + count, "-a53cc", embedCaptions ? "1" : "0", "-c:a", "copy", "-c:s", "copy", "-max_muxing_queue_size", "4096",
            "-progress", progress ?? (output == "pipe:1" ? "pipe:2" : "pipe:1"), "-f", "matroska", output]);
        return args;
    }
}

internal sealed record CopiedTrack(string Codec, long Packets, double? Duration);

internal sealed record Probe(double Duration, string Video, string? FieldOrder, string[] Audio, double FrameRate, long Frames = 0,
    bool ClosedCaptions = false, int Subtitles = 0, int SubRip = 0, CopiedTrack[]? Tracks = null,
    int AudioDecodeWarnings = 0, string? VideoDecodeError = null, double? VideoDuration = null)
{
    public static double Rate(string? fraction)
    {
        if (fraction?.Split('/') is [var n, var d] &&
            int.TryParse(n, CultureInfo.InvariantCulture, out int numerator) && numerator > 0 &&
            int.TryParse(d, CultureInfo.InvariantCulture, out int denominator) && denominator > 0)
            return (double)numerator / denominator;
        return 0;
    }

    public double ExpectedFrames(Cadence cadence) => Duration * FrameRate * (cadence switch
    {
        Cadence.Progressive => 1.0,
        Cadence.Telecine => 0.8, // decimate drops one per five
        _ => 2.0 // bwdif=send_field for mixed and interlaced
    });
}

internal static class EncoderError
{
    public const string FilterFailure = "Error reinitializing filters";
    public static string Exit(int status, bool filterFailure) => filterFailure
        ? $"FFmpeg: {FilterFailure} (exit {status}); original kept"
        : $"FFmpeg exited with status {status}";
}

internal static class DecodeArguments
{
    public static string[] Video(string input, int threads, bool verbose = false) =>
        ["-nostdin", "-v", verbose ? "verbose" : "error", "-nostats", "-xerror", "-threads", threads.ToString(CultureInfo.InvariantCulture),
         "-an", "-sn", "-i", input, "-map", "0:v:0", "-fps_mode", "passthrough",
         "-progress", input == "pipe:0" ? "pipe:2" : "pipe:1",
         "-f", "null", "-"];
}

internal sealed record Verification(IReadOnlyList<string> Reasons)
{
    public bool Passed => Reasons.Count == 0;

    public static Verification Compare(Probe source, Probe output, bool extracted = false, Cadence cadence = Cadence.Progressive)
    {
        var reasons = new List<string>();
        if (!double.IsFinite(source.Duration) || !double.IsFinite(output.Duration) ||
            source.Duration <= 0 || output.Duration <= 0 ||
            Math.Abs(output.Duration - source.Duration) > Math.Max(1, source.Duration * .005))
            reasons.Add($"Invalid or mismatched duration: {source.Duration}s → {output.Duration}s");
        if (output.Video != "hevc") reasons.Add("Expected HEVC video");
        if (source.VideoDuration is double span && (output.VideoDuration is not double actualVideo ||
            !double.IsFinite(actualVideo) || actualVideo < span - Math.Max(1, span * .005)))
            reasons.Add("Video packet timeline is shorter than the source");
        if (output.VideoDecodeError != null) reasons.Add("Video decode failed: " + output.VideoDecodeError);
        else if (output.Frames <= 0) reasons.Add("No decoded video frames");
        else
        {
            // A file can have valid end timestamps and full audio despite large
            // gaps in the picture. Allow 10% for moderate broadcast damage.
            var expected = source.ExpectedFrames(cadence);
            if (!double.IsFinite(expected) || expected <= 0) reasons.Add("Cannot verify source frame rate");
            else if (output.Frames < expected * .90)
                reasons.Add($"Too few decoded frames: {output.Frames} of approximately {expected:F0} expected");
        }
        if (output.Subtitles != source.Subtitles + (extracted ? 1 : 0) ||
            (extracted && output.SubRip <= source.SubRip)) reasons.Add("Missing subtitle or extracted caption track");
        if (source.ClosedCaptions && !output.ClosedCaptions && !extracted)
            reasons.Add("A/53 detected but no captions survived");
        if (source.Audio.Length != output.Audio.Length) reasons.Add("Audio stream count changed");
        else if (!source.Audio.SequenceEqual(output.Audio)) reasons.Add("Audio codecs changed");
        // Copy preserves broadcast damage. Decoder warnings are telemetry, not a
        // reason to reject a track whose packets and timeline survived the remux.
        if (source.Tracks is { } original)
        {
            if (output.Tracks is not { } tracks || tracks.Length != original.Length + (extracted ? 1 : 0))
                reasons.Add("Copied stream count changed");
            else
            {
                for (int i = 0; i < original.Length; i++)
                {
                    var before = original[i];
                    var after = tracks[i];
                    if (before.Codec != after.Codec || after.Packets <= 0)
                        reasons.Add($"Missing packets or changed codec on track {i} ({before.Codec})");
                    if (before.Duration is double duration && (after.Duration is not double actual ||
                        Math.Abs(duration - actual) > Math.Max(1, duration * .005)))
                        reasons.Add($"Packet duration changed on track {i} ({before.Codec})");
                }
                if (extracted && (tracks[^1].Codec != "subrip" || tracks[^1].Packets <= 0))
                    reasons.Add("Extracted caption stream has no SubRip packets");
            }
        }
        return new(reasons);
    }
}
