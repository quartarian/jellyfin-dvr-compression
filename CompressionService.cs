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
    private sealed class Running(Assignment slot, CancellationTokenSource stop)
    {
        public Assignment Slot { get; } = slot;
        public CancellationTokenSource Stop { get; } = stop;
        public Task Work { get; set; } = Task.CompletedTask;
        private bool _reachedEncoding;

        // Serialize the busy decision with the persisted probing → encoding boundary.
        public void BeginEncoding(Action transition)
        {
            lock (this)
            {
                Stop.Token.ThrowIfCancellationRequested();
                transition();
                _reachedEncoding = true;
            }
        }

        public void OnBusy()
        {
            lock (this)
                if (Slot.CancelWhenBusy(_reachedEncoding)) Stop.Cancel();
        }
    }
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
        // One independent publisher serializes library mutations without reserving an encoder.
        Task publishing = Task.CompletedTask;
        CancellationTokenSource? publishStop = null;
        // Each worker's current slots share a loss signal, independent of administrative stops.
        var outages = new Dictionary<Worker, CancellationTokenSource>();
        try
        {
            do
            {
                try
                {
                    if (publishing.IsCompleted && publishStop != null)
                    {
                        publishStop.Dispose();
                        publishStop = null;
                        await publishing;
                    }
                    foreach (var item in running.Values.Where(r => r.Work.IsCompleted).ToArray())
                    {
                        running.Remove(item.Slot.Name);
                        item.Stop.Dispose();
                        await item.Work;
                    }
                    foreach (var (worker, loss) in outages.ToArray())
                    {
                        if (loss.IsCancellationRequested && _health.TryGetValue(worker, out var health) && health.Online)
                            _health[worker] = (DateTimeOffset.UtcNow, false);
                        if (running.Values.Any(item => item.Slot.Remote == worker)) continue;
                        outages.Remove(worker);
                        loss.Dispose();
                    }

                    if (Config is not { Enabled: true } settings)
                    {
                        publishStop?.Cancel();
                        foreach (var item in running.Values) item.Stop.Cancel();
                        _health.Clear();
                        _previous.Clear();
                        _eligible.Clear();
                        nextScan = DateTime.MinValue;
                        continue;
                    }

                    if (publishStop == null && jobs.NextPublication() is { } pending)
                    {
                        publishStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        publishing = replacement.Publish(pending, () => InDvrFolder(pending.Original.Path, Roots()),
                            Busy, publishStop.Token);
                    }
                    var workers = settings.Workers.Where(w => w.Enabled).ToArray();
                    foreach (var item in running.Values)
                        if (item.Slot.Remote is { } assigned && !workers.Contains(assigned)) item.Stop.Cancel();
                    await CheckWorkers(workers, stoppingToken);
                    foreach (var (worker, loss) in outages)
                        if (_health.TryGetValue(worker, out var health) && !health.Online) await loss.CancelAsync();
                    var slots = _policy.Available(workers, w => _health[w].Online &&
                        !(outages.TryGetValue(w, out var loss) && loss.IsCancellationRequested),
                        running.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), DateTimeOffset.UtcNow,
                        settings.LocalFallbackHours);
                    bool scan = DateTime.UtcNow >= nextScan;
                    if (!scan && running.Count == 0 && _eligible.Count == 0) continue;
                    if (await Busy(stoppingToken))
                    {
                        foreach (var item in running.Values) item.OnBusy();
                        continue;
                    }

                    if (scan)
                    {
                        nextScan = DateTime.UtcNow.AddMinutes(5);
                        _eligible.Clear();
                        await Discover(settings, stoppingToken);
                    }

                    if (_eligible.Count == 0) continue;
                    var ready = await WorkerPolicy.ReadySlots(slots, async worker =>
                    {
                        if (!settings.WorkerLoadCheckEnabled) return true;
                        var load = await remote.MeasureLoad(worker, stoppingToken);
                        if (settings.CanDispatch(load)) return true;
                        if (scan) logger.LogInformation("Waiting for idle SSH worker {Worker}: {Load}",
                            worker.Name, load?.ToString() ?? "CPU/GPU readings unavailable");
                        return false;
                    });
                    if (ready.Length == 0 || Config != settings) continue;
                    if (await Busy(stoppingToken))
                    {
                        foreach (var item in running.Values) item.OnBusy();
                        continue;
                    }
                    foreach (var slot in ready)
                    {
                        if (_eligible.Count == 0) break;
                        CancellationTokenSource? outage = null;
                        if (slot.Remote is { } remoteWorker)
                        {
                            if (!outages.TryGetValue(remoteWorker, out outage))
                                outages[remoteWorker] = outage = new CancellationTokenSource();
                            if (outage.IsCancellationRequested) continue;
                        }
                        while (_eligible.TryDequeue(out var job))
                        {
                            if (Config is not { Enabled: true, CompressRecordedAfter: { } cutoff } current) break;
                            if (!jobs.TryClaim(job.Id, slot.Name, cutoff, out var captionRetry)) continue;
                            var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, outage?.Token ?? default);
                            var item = new Running(slot, stop);
                            running.Add(slot.Name, item);
                            item.Work = ProcessJob(job.Id, job.Source, current, item, outage, captionRetry, stop.Token);
                            break;
                        }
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
            publishStop?.Cancel();
            try { await Task.WhenAll(running.Values.Select(r => r.Work).Append(publishing)); }
            finally
            {
                publishStop?.Dispose();
                foreach (var item in running.Values) item.Stop.Dispose();
                foreach (var loss in outages.Values) loss.Dispose();
            }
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
            (!string.IsNullOrEmpty(t.ExternalId) && recordings.GetActiveRecordingPath(t.ExternalId) != null)) ||
            sessions.Sessions.Any(s => s.NowPlayingItem != null);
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
        // Jellyfin 12.4 DefaultLiveTvService excludes Completed from GetTimersAsync,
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
        var cutoff = RecordingWindow.Cutoff(settings.CompressRecordedAfter, DateTime.UtcNow);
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
                if (!InDvrFolder(path, roots) || Source.Inspect(path) is not { } source || handled.Contains(source)) continue;
                var end = RecordingWindow.End(timer, source.Mtime);
                if (!RecordingWindow.Includes(end, cutoff) || !observed.Add(source)) continue;
                var age = (DateTime.UtcNow - new DateTime(source.Mtime, DateTimeKind.Utc)).TotalHours;
                if (!_previous.Contains(source) || age < Math.Max(0, settings.DelayHours)) continue;
                if (age < settings.HealthTimeoutHours && File.Exists(health) && !HasDecode(health, source.Path)) continue;
                // Older queue entries used mtime; refresh their ordering from the actual timer too.
                jobs.Enqueue(source, library.FindByPath(source.Path, false)?.Id.ToString("N"), end);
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

    private async Task<(Probe Output, string Decoder)> CheckOutput(LocalEncoder local, Running running,
        string path, CancellationToken ct)
    {
        var worker = running.Slot.Remote;
        var output = await local.ProbeAsync(path, ct);
        if (output.Audio.Length > 0)
        {
            try { output = output with { AudioDecodeWarnings = await local.AudioWarnings(path, ct) }; }
            catch (TimeoutException ex)
            {
                logger.LogWarning(ex, "Audio diagnostics timed out for {Path}", path);
                output = output with { AudioDecodeWarnings = 1 };
            }
        }

        var decoder = "local";
        try
        {
            // Probe worker health again after the (possibly hours-long) encode.
            // Only an unavailable worker or broken transport warrants local fallback.
            if (worker != null && (await remote.Test(worker, ct)).Reachable)
            {
                decoder = worker.Name;
                try
                {
                    var frames = await remote.DecodeVideo(worker, path, ct);
                    return (output with { Frames = frames }, decoder);
                }
                catch (Exception ex) when (ex is not InvalidDataException && !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Video verification transport failed on {Worker}; verifying locally", decoder);
                }
                decoder = "local";
            }
            if (worker == null && await Busy(ct)) running.OnBusy();
            var decoded = worker == null ? await local.DecodeVideo(path, ct) :
                await IdleDecode.Run(token => local.DecodeVideo(path, token), Busy, ct);
            return (output with { Frames = decoded }, decoder);
        }
        catch (InvalidDataException ex)
        {
            return (output with { VideoDecodeError = ex.Message }, decoder);
        }
    }

    // Probing and caption extraction can take minutes. A deferral refunds the
    // claim and returns the job to discovery without signalling a worker outage.
    private async Task<bool> RecheckLoad(long id, Worker worker, CancellationToken ct)
    {
        var load = Config is { WorkerLoadCheckEnabled: true } ? await remote.MeasureLoad(worker, ct) : null;
        ct.ThrowIfCancellationRequested();
        if (Config is { Enabled: true } current && current.Workers.Contains(worker) && current.CanDispatch(load))
            return true;
        jobs.Move(id, "queued", $"Waiting for idle worker {worker.Name}: {load?.ToString() ?? "CPU/GPU readings unavailable"}");
        return false;
    }

    private async Task ProcessJob(long id, Source source, CompressionConfig settings, Running running,
        CancellationTokenSource? outage, bool captionRetry, CancellationToken ct)
    {
        var slot = running.Slot;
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
        string? decision = null;
        try
        {
            if (!InDvrFolder(path, Roots()) || Source.Inspect(path) != source) throw new IOException("Source changed before probing");
            if (File.Exists(partial) || File.Exists(staged)) throw new IOException("Staging file already exists");
            var runner = new LocalEncoder(encoder, Math.Clamp(settings.LocalThreads, 1, 256));
            var fingerprint = await Replacement.Fingerprint(path, ct);
            var input = await runner.ProbeAsync(path, ct);
            if (await Busy(ct)) running.OnBusy();
            var samples = await runner.Sample(path, input.Duration, ct);
            var cadence = Idet.Decide(input.FieldOrder, samples, input.FrameRate);
            if (await Busy(ct)) running.OnBusy();
            var extracted = await runner.ExtractCaptions(path, srt, ct);
            string? captionWarning = captionRetry ? EncoderArguments.CaptionWarning : null;
            var captions = captionWarning ?? (extracted ? "SRT extracted" : input.ClosedCaptions ? "A/53 only" : "none");
            if (slot.Remote is { } target && !await RecheckLoad(id, target, ct)) return;
            if (await Busy(ct)) running.OnBusy();
            running.BeginEncoding(() => jobs.Move(id, "encoding", cadence: cadence,
                decision: JsonSerializer.Serialize(new { input, samples, fingerprint, captionWarning }),
                output: partial, captions: captions, fingerprint: fingerprint));
            jobs.Log(id, $"{cadence}; captions: {captions}; worker: {slot.Name}");
            void Report(string line)
            {
                if (WorkerProtocol.Progress(line, input.Duration) is int percent) jobs.Report(id, percent);
            }

            if (slot.Remote is { } worker)
            {
                try
                {
                    await remote.Encode(worker, path, partial, cadence, Report, ct, embedCaptions: !captionRetry);
                }
                catch (AbnormalExit ex) when (!captionRetry)
                {
                    if (!jobs.StartCaptionRetry(id)) throw;
                    if (!await RecheckLoad(id, worker, ct)) return;
                    captionWarning = EncoderArguments.CaptionWarning;
                    jobs.Log(id, $"{ex.Message}; retrying once: {captionWarning}");
                    await remote.Encode(worker, path, partial, cadence, Report, ct, embedCaptions: false);
                }
            }
            else
            {
                localStarted = true;
                await runner.Encode(path, partial, cadence, Report, ct, embedCaptions: !captionRetry);
            }
            if (slot.Remote != null || extracted)
            {
                candidate = indexed;
                try { await runner.Remux(partial, indexed, extracted ? srt : null, ct); }
                finally { File.Delete(partial); }
            }
            jobs.Report(id, 99);
            jobs.Move(id, "verifying", output: candidate);
            var (output, videoDecoder) = await CheckOutput(runner, running, candidate, ct);
            decision = JsonSerializer.Serialize(new
            {
                input, samples, fingerprint, videoDecoder, videoFrames = output.Frames, expectedFrames = input.ExpectedFrames(cadence),
                videoDecodeError = output.VideoDecodeError, audioDecodeWarnings = output.AudioDecodeWarnings,
                outputTracks = output.Tracks, outputVideoDuration = output.VideoDuration, captionWarning
            });
            var check = Verification.Compare(input, output, extracted, cadence);
            if (!check.Passed) throw new InvalidDataException(string.Join("; ", check.Reasons));
            var outputHash = await Replacement.Fingerprint(candidate, ct);
            if (!InDvrFolder(path, Roots()) || Source.Inspect(path) != source) throw new IOException("Source changed during job");
            ct.ThrowIfCancellationRequested();
            var bytes = new FileInfo(candidate).Length;
            File.Move(candidate, staged);
            jobs.Move(id, "staged", decision: decision, output: staged, bytes: bytes, outputHash: outputHash,
                publishIntent: replaceRequested && Config is { Enabled: true, ReplaceOriginals: true },
                captions: captionWarning != null ? (extracted ? "SRT verified; " : "") + captionWarning :
                    extracted ? "SRT verified" : output.ClosedCaptions ? "A/53 preserved" : "none");
            verifiedStage = true;
            logger.LogInformation("Staged {Path} as {Output}: {Old} → {New} bytes", path, staged, source.Size, bytes);
        }
        catch (WorkerFailure ex)
        {
            await outage!.CancelAsync();
            jobs.Move(id, "queued", ex.Message);
            logger.LogWarning(ex, "Worker lost while processing {Path}", path);
        }
        catch (TransferFailure ex) when (!ct.IsCancellationRequested)
        {
            jobs.TransferFailed(id, ex.Message);
            logger.LogWarning(ex, "Job transfer failed for {Path}", path);
        }
        catch (Exception) when (ct.IsCancellationRequested && !verifiedStage)
        {
            if (outage?.IsCancellationRequested == true)
            {
                jobs.Move(id, "queued", $"Worker unavailable: {slot.Remote!.Name}");
                return;
            }
            // Preserve interrupted work without reusing it or blocking the next attempt.
            string? interrupted = null;
            if (localStarted && File.Exists(partial))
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
            if (!verifiedStage) jobs.Move(id, "failed", ex.Message, decision: decision);
            logger.LogError(ex, "DVR Compression failed for {Path}", path);
        }
        finally
        {
            if (File.Exists(srt)) File.Delete(srt);
            if (File.Exists(indexed)) File.Delete(indexed);
        }
    }
}
