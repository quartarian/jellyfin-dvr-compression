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
    public bool CpuOnly { get; set; }
    private int _maxJobs = 1;
    public int MaxJobs
    {
        get => _maxJobs;
        set => _maxJobs = Math.Clamp(value, 1, 8);
    }
    public bool Enabled { get; set; }
}

internal enum CommandFailure { AbnormalExit, NonzeroExit, Transfer }

internal static class WorkerProtocol
{
    // A pump exception is secondary to the server's exit report. No status on
    // an open channel (e.g. a local write failure) is not a process crash.
    public static CommandFailure Classify(int? status, string? signal, bool channelClosed) =>
        signal != null || (channelClosed && status == null) ? CommandFailure.AbnormalExit :
        status is not null and not 0 ? CommandFailure.NonzeroExit : CommandFailure.Transfer;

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

internal sealed record Assignment(Worker? Remote, int Number = 1)
{
    public string Name => Remote == null ? "local" : Remote.MaxJobs == 1 ? Remote.Name : $"{Remote.Name}#{Number}";

    public bool CancelWhenBusy(bool reachedEncoding) => Remote == null || !reachedEncoding;
}

// The remote encode is complete. Cancel and retry just the local fallback decoder
// if playback starts, leaving the parent token and verified candidate path intact.
internal static class IdleDecode
{
    public static async Task<long> Run(Func<CancellationToken, Task<long>> decode,
        Func<CancellationToken, Task<bool>> busy, CancellationToken ct, int pollMilliseconds = 15000)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            while (await busy(ct)) await Task.Delay(pollMilliseconds, ct);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var work = decode(stop.Token);
            try
            {
                while (!work.IsCompleted)
                {
                    if (await Task.WhenAny(work, Task.Delay(pollMilliseconds, ct)) == work) break;
                    ct.ThrowIfCancellationRequested();
                    if (await busy(ct)) break;
                }
            }
            finally
            {
                if (!work.IsCompleted)
                {
                    await stop.CancelAsync();
                    try { await work; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
            if (!work.IsCanceled || !stop.IsCancellationRequested) return await work;
        }
    }
}

internal sealed class WorkerPolicy
{
    private DateTimeOffset? _offlineSince;

    // Apply load only after availability has accounted for outages. Sample each
    // worker once per dispatch cycle, even when it has multiple free slots.
    public static async Task<Assignment[]> ReadySlots(IEnumerable<Assignment> available,
        Func<Worker, Task<bool>> idle)
    {
        var slots = available.ToArray();
        var checks = slots.Select(s => s.Remote).OfType<Worker>().Distinct().ToDictionary(w => w, idle);
        await Task.WhenAll(checks.Values);
        return slots.Where(s => s.Remote == null || checks[s.Remote].Result).ToArray();
    }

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
            return online.SelectMany(w => Enumerable.Range(1, w.MaxJobs).Select(n => new Assignment(w, n)))
                .DistinctBy(slot => slot.Name, StringComparer.OrdinalIgnoreCase)
                .Where(slot => !busy.Contains(slot.Name));
        if (!busy.Contains("local") && (enabled.Count == 0 ||
            (now - _offlineSince!.Value).TotalHours >= Math.Max(0, fallbackHours)))
            return [new Assignment(null)];
        return [];
    }
}
