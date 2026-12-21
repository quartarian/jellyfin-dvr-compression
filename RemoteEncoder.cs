using System.Text;
using MediaBrowser.Common.Configuration;
using Renci.SshNet;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed record WorkerTest(bool Reachable, string? Fingerprint, string? Version, string? Error);
internal sealed class WorkerFailure(string message, Exception cause) : IOException(message, cause) { }

internal sealed class RemoteEncoder(IApplicationPaths paths)
{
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
            return new(true, fingerprint, version, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var reason = fingerprint != null && !WorkerProtocol.Trusted(worker.HostKeySha256, fingerprint)
                ? "Host key missing or mismatched; authentication refused" : ex.Message;
            return new(false, fingerprint, null, reason);
        }
    }

    public async Task Encode(Worker worker, string path, string partial, Cadence cadence,
        Action<string> report, CancellationToken ct)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        // CreateNew establishes ownership. Never remove another job's file on failure.
        var destination = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (destination)
            {
                using var key = LoadKey(worker.PrivateKeyPath);
                using var client = Client(worker, key);
                await client.ConnectAsync(ct);
                var args = EncoderArguments.Build("pipe:0", "pipe:1", cadence, Math.Clamp(worker.Threads, 1, 256));
                using var command = client.CreateCommand(WorkerProtocol.Command(worker.FfmpegPath, args));
                await Transfer(client, command, source, destination, report, ct);
            }
        }
        catch (Exception ex)
        {
            File.Delete(partial);
            ct.ThrowIfCancellationRequested();
            throw new WorkerFailure($"{worker.Name}: {ex.Message}", ex);
        }
    }

    public async Task<long> DecodeVideo(Worker worker, string path, CancellationToken ct)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var key = LoadKey(worker.PrivateKeyPath);
        using var client = Client(worker, key);
        await client.ConnectAsync(ct);
        var args = DecodeArguments.Video("pipe:0", Math.Clamp(worker.Threads, 1, 256));
        using var command = client.CreateCommand(WorkerProtocol.Command(worker.FfmpegPath, args));
        return await Transfer(client, command, source, Stream.Null, _ => { }, ct);
    }

    private static async Task<long> Transfer(SshClient client, SshCommand command, Stream source, Stream destination,
        Action<string> report, CancellationToken ct)
    {
        var limit = TimeSpan.FromMinutes(10);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(limit);
        var token = stop.Token;
        var execution = command.ExecuteAsync();
        using var abort = token.Register(() =>
        {
            // The shell was replaced by exec. Signal that process, then break blocked channel I/O
            // even on servers that ignore SSH signal requests.
            try { command.CancelAsync(forceKill: true); } catch (Exception) { /* lost connection */ }
            try { client.Disconnect(); } catch (Exception) { /* already disconnected */ }
        });

        async Task Upload()
        {
            using var stdin = command.CreateInputStream(); // Dispose sends SSH EOF, not channel close.
            await source.CopyToAsync(stdin, 131072, token);
        }

        var tail = new StringBuilder();
        long lastFrame = 0;
        async Task Diagnostics()
        {
            using var reader = new StreamReader(command.ExtendedOutputStream);
            var buffer = new char[4096];
            var line = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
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
        var pumps = new List<Task> { execution, Diagnostics(),
            command.OutputStream.CopyToAsync(destination, 131072, token), Upload() };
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
