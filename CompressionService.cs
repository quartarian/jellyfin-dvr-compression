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
    RemoteEncoder remote, LibraryReplacement replacement, ILogger<CompressionService> logger) : BackgroundService
{
    private sealed record Running(Assignment Slot, CancellationTokenSource Stop, Task<bool> Lost);
    private readonly Dictionary<Worker, (DateTimeOffset Checked, bool Online)> _health = [];
    private readonly WorkerPolicy _policy = new();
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
        var running = new Dictionary<string, Running>(StringComparer.OrdinalIgnoreCase);
        try
        {
            do
            {
                try
                {
                    foreach (var item in running.Values.Where(r => r.Lost.IsCompleted).ToArray())
                    {
                        running.Remove(item.Slot.Name);
                        item.Stop.Dispose();
                        if (await item.Lost && item.Slot.Remote is { } failed)
                            _health[failed] = (DateTimeOffset.UtcNow, false);
                    }

                    if (Config is not { Enabled: true } settings)
                    {
                        foreach (var item in running.Values) item.Stop.Cancel();
                        _health.Clear();
                        _previous.Clear();
                        _eligible.Clear();
                        nextScan = DateTime.MinValue;
                        continue;
                    }

                    var workers = settings.Workers.Where(w => w.Enabled).ToArray();
                    foreach (var item in running.Values)
                        if (item.Slot.Remote is { } assigned && !workers.Contains(assigned)) item.Stop.Cancel();
                    await CheckWorkers(workers, stoppingToken);
                    var slots = _policy.Available(workers, w => _health[w].Online,
                        running.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), DateTimeOffset.UtcNow,
                        settings.LocalFallbackHours);
                    bool scan = DateTime.UtcNow >= nextScan;
                    if (!scan && running.Count == 0 && _eligible.Count == 0) continue;
                    if (await Busy(stoppingToken))
                    {
                        foreach (var item in running.Values) item.Stop.Cancel();
                        continue;
                    }

                    if (scan)
                    {
                        nextScan = DateTime.UtcNow.AddMinutes(5);
                        _eligible.Clear();
                        await Discover(settings, stoppingToken);
                    }

                    foreach (var slot in slots)
                    {
                        if (!_eligible.TryDequeue(out var job)) break;
                        var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        running.Add(slot.Name, new(slot, stop,
                            ProcessJob(job.Id, job.Source, settings, slot, stop.Token)));
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    foreach (var item in running.Values) item.Stop.Cancel();
                    logger.LogWarning(ex, "DVR Compression scheduler error");
                }
            }
            while (await tick.WaitForNextTickAsync(stoppingToken));
        }
        finally
        {
            foreach (var item in running.Values) item.Stop.Cancel();
            try { await Task.WhenAll(running.Values.Select(r => r.Lost)); }
            finally { foreach (var item in running.Values) item.Stop.Dispose(); }
        }
    }

    private async Task CheckWorkers(Worker[] workers, CancellationToken ct)
    {
        foreach (var old in _health.Keys.Except(workers).ToArray()) _health.Remove(old);
        var checks = workers.Distinct().Where(w => !_health.TryGetValue(w, out var status) ||
            DateTimeOffset.UtcNow - status.Checked >= TimeSpan.FromMinutes(5))
            .Select(async worker => (worker, result: string.IsNullOrWhiteSpace(worker.HostKeySha256)
                ? new WorkerTest(false, null, null, "No pinned host key")
                : await remote.Test(worker, ct)));
        foreach (var (worker, result) in await Task.WhenAll(checks))
        {
            _health[worker] = (DateTimeOffset.UtcNow, result.Reachable);
            if (!result.Reachable) logger.LogWarning("Worker {Worker}: {Error}", worker.Name, result.Error);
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

    // True signals a lost worker so the scheduler can invalidate its cached health.
    private async Task<bool> ProcessJob(long id, Source source, CompressionConfig settings, Assignment slot, CancellationToken ct)
    {
        var path = source.Path;
        var prefix = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileNameWithoutExtension(path));
        var partial = prefix + ".partial.mkv";
        var staged = prefix + ".compressed.mkv";
        var indexed = prefix + $".indexed-{Guid.NewGuid():N}.mkv";
        var srt = prefix + $".captions-{Guid.NewGuid():N}.srt";
        var candidate = partial;
        bool localStarted = false;
        bool verifiedStage = false;
        bool replaceRequested = settings.ReplaceOriginals;
        jobs.Move(id, "probing", worker: slot.Name);
        try
        {
            if (!InDvrFolder(path, Roots()) || Source.Inspect(path) != source) throw new IOException("Source changed before probing");
            if (File.Exists(partial) || File.Exists(staged)) throw new IOException("Staging file already exists");
            var runner = new LocalEncoder(encoder, Math.Clamp(settings.LocalThreads, 1, 256));
            var fingerprint = await Replacement.Fingerprint(path, ct);
            var input = await runner.ProbeAsync(path, ct);
            var samples = await runner.Sample(path, input.Duration, ct);
            var cadence = Idet.Decide(input.FieldOrder, samples);
            var extracted = await runner.ExtractCaptions(path, srt, ct);
            var captions = extracted ? "SRT extracted" : input.ClosedCaptions ? "A/53 only" : "none";
            jobs.Move(id, "encoding", cadence: cadence, decision: JsonSerializer.Serialize(new { input, samples, fingerprint }),
                output: partial, captions: captions, fingerprint: fingerprint);
            jobs.Log(id, $"{cadence}; captions: {captions}; worker: {slot.Name}");
            void Report(string line)
            {
                if (WorkerProtocol.Progress(line, input.Duration) is int percent) jobs.Report(id, percent);
            }

            if (slot.Remote is { } worker)
            {
                await remote.Encode(worker, path, partial, cadence, Report, ct);
            }
            else
            {
                localStarted = true;
                await runner.Encode(path, partial, cadence, Report, ct);
            }
            if (slot.Remote != null || extracted)
            {
                candidate = indexed;
                try { await runner.Remux(partial, indexed, extracted ? srt : null, ct); }
                finally { File.Delete(partial); }
            }
            jobs.Report(id, 99);
            jobs.Move(id, "verifying", output: candidate);
            var output = await runner.CheckOutput(candidate, ct);
            var check = Verification.Compare(input, output, extracted);
            if (!check.Passed) throw new InvalidDataException(string.Join("; ", check.Reasons));
            var outputHash = await Replacement.Fingerprint(candidate, ct);
            if (!InDvrFolder(path, Roots()) || Source.Inspect(path) != source) throw new IOException("Source changed during job");
            ct.ThrowIfCancellationRequested();
            var bytes = new FileInfo(candidate).Length;
            File.Move(candidate, staged);
            jobs.Move(id, "staged", output: staged, bytes: bytes, outputHash: outputHash,
                captions: extracted ? "SRT verified" : output.ClosedCaptions ? "A/53 preserved" : "none");
            verifiedStage = true;
            logger.LogInformation("Staged {Path} as {Output}: {Old} → {New} bytes", path, staged, source.Size, bytes);
            if (replaceRequested)
                await replacement.Publish(id, source, fingerprint, staged, bytes, outputHash, check,
                    () => InDvrFolder(path, Roots()), Busy, ct);
        }
        catch (WorkerFailure ex)
        {
            jobs.WorkerLost(id, ex.Message);
            logger.LogWarning(ex, "Worker lost while processing {Path}", path);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !verifiedStage)
        {
            // Preserve interrupted work without reusing it or blocking the next attempt.
            string? interrupted = null;
            if (localStarted && File.Exists(partial))
            {
                interrupted = prefix + $".interrupted-{Guid.NewGuid():N}.mkv";
                try { File.Move(partial, interrupted); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    jobs.Move(id, "failed", "Could not preserve interrupted output: " + ex.Message);
                    return false;
                }
            }
            jobs.Move(id, "queued", "Interrupted; waiting for idle server", output: interrupted);
        }
        catch (Exception ex)
        {
            if (!verifiedStage) jobs.Move(id, "failed", ex.Message);
            logger.LogError(ex, "DVR Compression failed for {Path}", path);
        }
        finally
        {
            if (File.Exists(srt)) File.Delete(srt);
            if (File.Exists(indexed)) File.Delete(indexed);
        }
        return false;
    }
}
