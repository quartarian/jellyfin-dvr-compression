using System.Buffers;
using System.Diagnostics;
using System.Text;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed record WorkerTest(bool Reachable, string? Fingerprint, string? Version, string? Error,
    string? UploadCipher = null, string? DownloadCipher = null);
internal sealed record ThroughputResult(long Bytes, double Seconds, string? UploadCipher, string? DownloadCipher);
internal sealed class WorkerFailure(string message, Exception cause) : IOException(message, cause) { }

internal sealed class RemoteEncoder(IApplicationPaths paths, ILogger<RemoteEncoder> logger)
{
    private const int BlockSize = 512 * 1024;

    private static FileStream OpenSource(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);

    private PrivateKeyFile LoadKey(string name)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("SSH keys require Unix permissions");
        var directory = Path.Combine(paths.DataPath, "dvr-compression");
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || Path.GetFileName(name) != name ||
            new DirectoryInfo(directory).LinkTarget != null)
            throw new ArgumentException("Use a key filename directly inside the dvr-compression data directory");
        var file = new FileInfo(Path.Combine(directory, name));
        if (!file.Exists || file.LinkTarget != null || file.Length > 65536)
            throw new IOException("Missing, linked or oversized private key");
        using var stream = file.OpenRead();
        if (File.GetUnixFileMode(stream.SafeFileHandle) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new IOException("Private key permissions must be 0600");
        return new PrivateKeyFile(stream);
    }

    private static SshClient Client(Worker worker, PrivateKeyFile key, Action<string>? observed = null)
    {
        if (observed == null && string.IsNullOrWhiteSpace(worker.HostKeySha256))
            throw new InvalidOperationException("No pinned host key");
        var client = new SshClient(worker.Host, worker.Port, worker.User, key)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        };
        client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);
        // SSH.NET 2026.0.1 ranks CTR first. Prefer the platform-accelerated AEAD
        // implementation on .NET 9, retaining the library's other supported choices.
        var ciphers = client.ConnectionInfo.Encryptions;
        foreach (var name in new[] { "chacha20-poly1305@openssh.com", "aes128-gcm@openssh.com" })
        {
            if (!ciphers.TryGetValue(name, out var cipher)) continue;
            ciphers.Remove(name);
            ciphers.Insert(0, name, cipher);
        }
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            var presented = "SHA256:" + e.FingerPrintSHA256;
            observed?.Invoke(presented);
            e.CanTrust = WorkerProtocol.Trusted(worker.HostKeySha256, presented);
        };
        return client;
    }

    public async Task<WorkerTest> Test(Worker worker, CancellationToken ct)
    {
        string? fingerprint = null;
        try
        {
            using var key = LoadKey(worker.PrivateKeyPath);
            using var client = Client(worker, key, value => fingerprint = value);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await client.ConnectAsync(timeout.Token);
            using var command = client.CreateCommand(WorkerProtocol.Command(worker.FfmpegPath, ["-version"]));
            await command.ExecuteAsync(timeout.Token);
            var version = command.Result.Split('\n', 2)[0].Trim();
            if (command.ExitStatus != 0 || !version.StartsWith("ffmpeg version", StringComparison.OrdinalIgnoreCase))
                return new(false, fingerprint, null, "Worker did not return an FFmpeg version");
            return new(true, fingerprint, version, null, client.ConnectionInfo.CurrentClientEncryption,
                client.ConnectionInfo.CurrentServerEncryption);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var reason = fingerprint != null && !WorkerProtocol.Trusted(worker.HostKeySha256, fingerprint)
                ? "Host key missing or mismatched; authentication refused" : ex.Message;
            return new(false, fingerprint, null, reason);
        }
    }

    public async Task<ThroughputResult> Benchmark(Worker worker, CancellationToken ct)
    {
        const long bytes = 1L << 30;
        var path = Path.Combine(paths.DataPath, "dvr-compression", Path.GetRandomFileName());
        using var source = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            1, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        source.SetLength(bytes); // Sparse zero file on Linux; exercise the same FileStream pump as a recording.
        using var key = LoadKey(worker.PrivateKeyPath);
        using var client = Client(worker, key);
        await client.ConnectAsync(ct);
        using var command = client.CreateCommand(WorkerProtocol.Command("wc", ["-c"]));
        using var response = new MemoryStream();
        var clock = Stopwatch.StartNew();
        await Transfer(client, command, source, response, _ => { }, ct);
        clock.Stop();
        if (!long.TryParse(Encoding.ASCII.GetString(response.ToArray()), out var received) || received != bytes)
            throw new IOException("SSH benchmark receiver did not confirm the full byte count");
        return new(received, clock.Elapsed.TotalSeconds, client.ConnectionInfo.CurrentClientEncryption,
            client.ConnectionInfo.CurrentServerEncryption);
    }

    public async Task Encode(Worker worker, string path, string partial, Cadence cadence,
        Action<string> report, CancellationToken ct)
    {
        using var source = OpenSource(path);
        // CreateNew establishes ownership. Never remove another job's file on failure.
        var destination = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            BlockSize, FileOptions.SequentialScan);
        try
        {
            await using (destination)
            {
                using var key = LoadKey(worker.PrivateKeyPath);
                using var client = Client(worker, key);
                await client.ConnectAsync(ct);
                logger.LogInformation("SSH worker {Worker}: upload {Upload}, download {Download}",
                    worker.Name, client.ConnectionInfo.CurrentClientEncryption, client.ConnectionInfo.CurrentServerEncryption);
                var args = EncoderArguments.Build("pipe:0", "pipe:1", cadence, Math.Clamp(worker.Threads, 1, 256));
                using var command = client.CreateCommand(WorkerProtocol.Command(worker.FfmpegPath, args));
                await Transfer(client, command, source, destination, report, ct);
            }
        }
        catch (Exception ex)
        {
            File.Delete(partial);
            ct.ThrowIfCancellationRequested();
            // A rejected input or failed FFmpeg process does not imply an outage for sibling jobs.
            if (ex is InvalidDataException) throw;
            throw new WorkerFailure($"{worker.Name}: {ex.Message}", ex);
        }
    }

    public async Task<long> DecodeVideo(Worker worker, string path, CancellationToken ct)
    {
        using var source = OpenSource(path);
        using var key = LoadKey(worker.PrivateKeyPath);
        using var client = Client(worker, key);
        await client.ConnectAsync(ct);
        var args = DecodeArguments.Video("pipe:0", Math.Clamp(worker.Threads, 1, 256));
        using var command = client.CreateCommand(WorkerProtocol.Command(worker.FfmpegPath, args));
        return await Transfer(client, command, source, Stream.Null, _ => { }, ct);
    }

    // ChannelInputStream.Write is synchronous and PipeStream.Read can wait on a monitor.
    // Long-running pumps avoid thread-pool dispatch per chunk and keep all three
    // directions draining independently, even when the remote channel window closes.
    private static Task Pump(Action action) => Task.Factory.StartNew(action, CancellationToken.None,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private readonly record struct PumpStats(long Bytes, double ReadSeconds, double WriteSeconds);

    private static PumpStats Copy(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        long bytes = 0, reads = 0, writes = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var start = Stopwatch.GetTimestamp();
                int count = from.Read(buffer, 0, BlockSize);
                var read = Stopwatch.GetTimestamp();
                reads += read - start;
                if (count == 0) break;
                // SSH.NET fragments writes to the peer's packet and receive-window limits.
                to.Write(buffer, 0, count);
                writes += Stopwatch.GetTimestamp() - read;
                bytes += count;
            }
            return new(bytes, reads / (double)Stopwatch.Frequency, writes / (double)Stopwatch.Frequency);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task<long> Transfer(SshClient client, SshCommand command, Stream source, Stream destination,
        Action<string> report, CancellationToken ct)
    {
        var limit = TimeSpan.FromMinutes(10);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(limit);
        var token = stop.Token;
        var clock = Stopwatch.StartNew();
        var execution = command.ExecuteAsync();
        using var abort = token.Register(() =>
        {
            // The shell was replaced by exec. Signal that process, then break blocked channel I/O
            // even on servers that ignore SSH signal requests.
            try { command.CancelAsync(forceKill: true); } catch (Exception) { /* lost connection */ }
            try { client.Disconnect(); } catch (Exception) { /* already disconnected */ }
        });

        PumpStats upload = default, download = default;
        void Upload()
        {
            using var stdin = command.CreateInputStream(); // Dispose sends SSH EOF, not channel close.
            upload = Copy(source, stdin, token);
        }

        var tail = new StringBuilder();
        long lastFrame = 0;
        void Diagnostics()
        {
            using var reader = new StreamReader(command.ExtendedOutputStream);
            var buffer = new char[4096];
            var line = new StringBuilder();
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                tail.Append(buffer, 0, count);
                if (tail.Length > 4096) tail.Remove(0, tail.Length - 4096);
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] != '\n')
                    {
                        if (line.Length < 1024) line.Append(buffer[i]);
                        continue;
                    }
                    var text = line.ToString().TrimEnd('\r');
                    line.Clear();
                    if (text.StartsWith("frame=", StringComparison.Ordinal) &&
                        long.TryParse(text.AsSpan(6), out var frame) && frame > lastFrame)
                    {
                        lastFrame = frame;
                        stop.CancelAfter(limit);
                    }
                    report(text);
                }
            }
        }

        // A failed writer (e.g. full disk) must stop the other pumps before waiting for them.
        var pumps = new List<Task> { execution, Pump(Diagnostics),
            Pump(() => download = Copy(command.OutputStream, destination, token)), Pump(Upload) };
        try
        {
            while (pumps.Count > 0)
            {
                var done = await Task.WhenAny(pumps);
                pumps.Remove(done);
                await done;
            }
            token.ThrowIfCancellationRequested();
            if (command.ExitStatus == null) throw new IOException("Worker disconnected without an exit status");
            if (command.ExitStatus != 0) throw new InvalidDataException($"FFmpeg exited {command.ExitStatus}: {tail}");
            logger.LogInformation(
                "SSH {Host}: {Up} bytes up, {Down} bytes down in {Elapsed:F2}s; source reads {Read:F2}s, " +
                "SSH writes including backpressure {Send:F2}s, destination writes {Write:F2}s",
                client.ConnectionInfo.Host, upload.Bytes, download.Bytes, clock.Elapsed.TotalSeconds,
                upload.ReadSeconds, upload.WriteSeconds, download.WriteSeconds);
            return lastFrame;
        }
        catch (Exception ex)
        {
            bool stalled = token.IsCancellationRequested;
            await stop.CancelAsync();
            try { await Task.WhenAll(pumps); } catch (Exception) { /* preserve first failure */ }
            ct.ThrowIfCancellationRequested();
            if (stalled) throw new TimeoutException("Remote FFmpeg stalled for ten minutes", ex);
            throw;
        }
    }
}
