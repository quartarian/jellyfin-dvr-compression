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
            var match = Regex.Match(log, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) throw new InvalidDataException("Missing idet summary");
            return match.Groups.Cast<Group>().Skip(1).Select(g => int.Parse(g.Value, CultureInfo.InvariantCulture)).ToArray();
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

    public static Cadence Decide(string? fieldOrder, IReadOnlyList<Idet> samples)
    {
        bool progressive = string.Equals(fieldOrder, "progressive", StringComparison.OrdinalIgnoreCase);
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
    public static List<string> Build(string input, string output, Cadence cadence, int threads, string? progress = null)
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
            "-x265-params", "pools=" + count, "-a53cc", "1", "-c:a", "copy", "-c:s", "copy", "-max_muxing_queue_size", "4096",
            "-progress", progress ?? (output == "pipe:1" ? "pipe:2" : "pipe:1"), "-f", "matroska", output]);
        return args;
    }
}

internal sealed record Probe(double Duration, string Video, string? FieldOrder, string[] Audio, long Frames = 0,
    bool ClosedCaptions = false, int Subtitles = 0, int SubRip = 0);

internal sealed record Verification(IReadOnlyList<string> Reasons)
{
    public bool Passed => Reasons.Count == 0;

    public static Verification Compare(Probe source, Probe output, bool extracted = false)
    {
        var reasons = new List<string>();
        if (!double.IsFinite(source.Duration) || !double.IsFinite(output.Duration) ||
            source.Duration <= 0 || output.Duration <= 0 ||
            Math.Abs(output.Duration - source.Duration) > Math.Max(1, source.Duration * .005))
            reasons.Add($"Invalid or mismatched duration: {source.Duration}s → {output.Duration}s");
        if (output.Video != "hevc") reasons.Add("Expected HEVC video");
        if (output.Frames <= 0) reasons.Add("No decoded video frames");
        if (output.Subtitles < source.Subtitles + (extracted ? 1 : 0) ||
            (extracted && output.SubRip <= source.SubRip)) reasons.Add("Missing subtitle or extracted caption track");
        if (source.ClosedCaptions && !output.ClosedCaptions && !extracted)
            reasons.Add("A/53 detected but no captions survived");
        if (source.Audio.Length != output.Audio.Length) reasons.Add("Audio stream count changed");
        else if (!source.Audio.SequenceEqual(output.Audio)) reasons.Add("Audio codecs changed");
        return new(reasons);
    }
}
