using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.LiveTv;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed class CompressionService(
    Jobs jobs, IApplicationPaths paths, ILiveTvManager liveTv, IRecordingsManager recordings,
    ISessionManager sessions, ILibraryManager library, IMediaEncoder encoder,
    ILogger<CompressionService> logger) : BackgroundService
{
    private HashSet<Source> _previous = [];
    private readonly Queue<(long Id, Source Source)> _eligible = new();
    private static CompressionConfig? Config => Plugin.Instance?.Configuration;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            jobs.Initialize();
            jobs.Recover();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not open DVR Compression jobs database");
            return;
        }

        await Task.Yield();
        var nextScan = DateTime.MinValue;
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(15));
        Task? running = null;
        CancellationTokenSource? attempt = null;
        try
        {
            do
            {
                try
                {
                    if (running is { IsCompleted: true })
                    {
                        var finished = running;
                        running = null;
                        attempt!.Dispose();
                        attempt = null;
                        await finished;
                    }

                    if (Config is not { Enabled: true } settings)
                    {
                        attempt?.Cancel();
                        _previous.Clear();
                        _eligible.Clear();
                        nextScan = DateTime.MinValue;
                        continue;
                    }

                    bool scan = DateTime.UtcNow >= nextScan;
                    if (!scan && running == null && _eligible.Count == 0) continue;
                    if (await Busy(stoppingToken))
                    {
                        attempt?.Cancel();
                        continue;
                    }

                    if (scan)
                    {
                        nextScan = DateTime.UtcNow.AddMinutes(5);
                        _eligible.Clear();
                        await Discover(settings, stoppingToken);
                    }

                    if (running != null || !_eligible.TryDequeue(out var job)) continue;
                    attempt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    running = ProcessJob(job.Id, job.Source, settings, attempt.Token);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    attempt?.Cancel();
                    logger.LogWarning(ex, "DVR Compression scheduler error");
                }
            }
            while (await tick.WaitForNextTickAsync(stoppingToken));
        }
        finally
        {
            attempt?.Cancel();
            if (running != null) await running;
            attempt?.Dispose();
        }
    }

    private async Task<bool> Busy(CancellationToken ct)
    {
        if (sessions.Sessions.Any(s => s.NowPlayingItem != null)) return true;
        var timers = (await liveTv.GetTimers(new TimerQuery(), ct)).Items;
        return timers.Any(t => t.Status == RecordingStatus.InProgress ||
            (!string.IsNullOrEmpty(t.ExternalId) && recordings.GetActiveRecordingPath(t.ExternalId) != null));
    }

    private string[] Roots() => recordings.GetRecordingFolders().SelectMany(f => f.Locations).ToArray();

    private static bool InDvrFolder(string path, string[] roots)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        foreach (var root in roots)
        {
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            // Only the configured root itself may be a link.
            var current = root;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if (new FileInfo(current).LinkTarget != null) return false;
            }
            return true;
        }
        return false;
    }

    private async Task Discover(CompressionConfig settings, CancellationToken ct)
    {
        // Jellyfin 10.11.6 DefaultLiveTvService excludes Completed from GetTimersAsync,
        // and TimerInfoDto has no RecordingPath. Read the built-in DVR's persisted timers.
        var file = Path.Combine(paths.DataPath, "livetv", "timers.json");
        if (!File.Exists(file))
        {
            _previous.Clear();
            return;
        }
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var timers = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var roots = Roots();
        var handled = jobs.AlreadyHandled();
        var pending = jobs.Pending().Select(job => job.Source).ToHashSet();
        var observed = new HashSet<Source>();
        var eligible = new HashSet<Source>();
        var health = Path.Combine(paths.DataPath, "recording-health", "reports.db");
        foreach (var timer in timers.RootElement.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!timer.TryGetProperty("Status", out var status) ||
                !string.Equals(status.ToString(), "Completed", StringComparison.OrdinalIgnoreCase) ||
                !timer.TryGetProperty("RecordingPath", out var recording) || recording.GetString() is not string path ||
                !path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (!InDvrFolder(path, roots) || Source.Inspect(path) is not { } source ||
                    handled.Contains(source) || !observed.Add(source)) continue;
                var age = (DateTime.UtcNow - new DateTime(source.Mtime, DateTimeKind.Utc)).TotalHours;
                if (!_previous.Contains(source) || age < Math.Max(0, settings.DelayHours)) continue;
                if (age < settings.HealthTimeoutHours && File.Exists(health) && !HasDecode(health, source.Path)) continue;
                if (!pending.Contains(source))
                    jobs.Enqueue(source, library.FindByPath(source.Path, false)?.Id.ToString("N"));
                eligible.Add(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                logger.LogWarning(ex, "Could not check DVR recording {Path}", path);
            }
        }
        _previous = observed;
        foreach (var job in jobs.Pending())
            if (eligible.Contains(job.Source)) _eligible.Enqueue(job);
    }

    private static bool HasDecode(string file, string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM scans s JOIN recordings r USING(item_id)
            WHERE r.path=$path AND s.kind='decode' LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$path", path);
        return cmd.ExecuteScalar() != null;
    }

    private async Task ProcessJob(long id, Source source, CompressionConfig settings, CancellationToken ct)
    {
        var path = source.Path;
        var prefix = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileNameWithoutExtension(path));
        var partial = prefix + ".partial.mkv";
        var staged = prefix + ".compressed.mkv";
        jobs.Move(id, "probing");
        try
        {
            if (!InDvrFolder(path, Roots()) || Source.Inspect(path) != source) throw new IOException("Source changed before probing");
            if (File.Exists(partial) || File.Exists(staged)) throw new IOException("Staging file already exists");
            if (settings.ReplaceOriginals) logger.LogWarning("Replacement is milestone 3; staging only for {Path}", path);
            var runner = new LocalEncoder(encoder, Math.Clamp(settings.LocalThreads, 1, 256));
            var input = await runner.ProbeAsync(path, ct);
            var samples = await runner.Sample(path, input.Duration, ct);
            var cadence = Idet.Decide(input.FieldOrder, samples);
            jobs.Move(id, "encoding", cadence: cadence, decision: JsonSerializer.Serialize(new { input, samples }), output: partial);
            await runner.Encode(path, partial, cadence, ct);
            jobs.Move(id, "verifying");
            var output = await runner.CheckOutput(partial, ct);
            var check = Verification.Compare(input, output);
            if (!check.Passed) throw new InvalidDataException(string.Join("; ", check.Reasons));
            if (!InDvrFolder(path, Roots()) || Source.Inspect(path) != source) throw new IOException("Source changed during job");
            ct.ThrowIfCancellationRequested();
            var bytes = new FileInfo(partial).Length;
            File.Move(partial, staged);
            jobs.Move(id, "staged", output: staged, bytes: bytes);
            logger.LogInformation("Staged {Path} as {Output}: {Old} → {New} bytes", path, staged, source.Size, bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Preserve interrupted work without reusing it or blocking the next attempt.
            string? interrupted = null;
            if (File.Exists(partial))
            {
                interrupted = prefix + $".interrupted-{Guid.NewGuid():N}.mkv";
                try { File.Move(partial, interrupted); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    jobs.Move(id, "failed", "Could not preserve interrupted output: " + ex.Message);
                    return;
                }
            }
            jobs.Move(id, "queued", "Interrupted; waiting for idle server", output: interrupted);
        }
        catch (Exception ex)
        {
            jobs.Move(id, "failed", ex.Message);
            logger.LogError(ex, "DVR Compression failed for {Path}", path);
        }
    }
}
