using System.Globalization;

namespace Jellyfin.Plugin.DvrCompression;

public sealed record Worker
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public string PrivateKeyPath { get; set; } = "";
    public string HostKeySha256 { get; set; } = "";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public int Threads { get; set; } = 2;
    public bool Enabled { get; set; }
}

internal static class WorkerProtocol
{
    private static string Quote(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException("NUL is not a shell argument");
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    public static string Command(string executable, IEnumerable<string> arguments)
    {
        if (string.IsNullOrWhiteSpace(executable) || executable.StartsWith('-'))
            throw new ArgumentException("Invalid FFmpeg executable");
        return "exec " + string.Join(" ", arguments.Prepend(executable).Select(Quote));
    }

    public static bool Trusted(string? pin, string presented) =>
        presented.Length == 50 && presented.StartsWith("SHA256:", StringComparison.Ordinal) &&
        string.Equals(pin?.Trim(), presented, StringComparison.Ordinal);

    public static int? Progress(string line, double duration)
    {
        const string key = "out_time_us=";
        if (duration <= 0 || !double.IsFinite(duration) || !line.StartsWith(key, StringComparison.Ordinal) ||
            !long.TryParse(line.AsSpan(key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
            return null;
        // Only successful verification earns 100%.
        return (int)Math.Clamp(us / 10000d / duration, 0, 99);
    }
}

internal sealed record Assignment(Worker? Remote)
{
    public string Name => Remote?.Name ?? "local";
}

internal sealed class WorkerPolicy
{
    private DateTimeOffset? _offlineSince;

    public IEnumerable<Assignment> Available(IEnumerable<Worker> workers, Func<Worker, bool> healthy,
        ISet<string> busy, DateTimeOffset now, int fallbackHours)
    {
        var enabled = workers.Where(w => w.Enabled && !string.IsNullOrWhiteSpace(w.Name) &&
            !w.Name.Equals("local", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var online = enabled.Where(healthy).ToList();
        if (online.Count > 0 || enabled.Count == 0) _offlineSince = null;
        else _offlineSince ??= now;

        // Saturated workers are still reachable: don't start a local encode just because they're busy.
        if (online.Count > 0)
            return online.Where(w => !busy.Contains(w.Name)).Select(w => new Assignment(w));
        if (!busy.Contains("local") && (enabled.Count == 0 ||
            (now - _offlineSince!.Value).TotalHours >= Math.Max(0, fallbackHours)))
            return [new Assignment(null)];
        return [];
    }
}
