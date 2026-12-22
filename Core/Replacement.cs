using System.Security.Cryptography;

namespace Jellyfin.Plugin.DvrCompression;

// A detached Jellyfin row is not the same as an explicit playback update.
// Keep values, not mutable UserItemData objects or their item-specific keys.
internal sealed record WatchState(bool Played = false, int Count = 0, long Position = 0,
    DateTime? LastPlayed = null, bool Favorite = false, double? Rating = null,
    int? Audio = null, int? Subtitle = null)
{
    public static readonly WatchState Empty = new();

    public WatchState Resolve(WatchState? source, WatchState? output, DateTime publishedAt)
    {
        var current = source == null || source == Empty ? this : source;
        if (current != this && LastPlayed.HasValue && !(current.LastPlayed >= LastPlayed))
            throw new IOException("Original has conflicting, older user data");
        // Playback on a recreated TS may start with an empty row. Preserve
        // preferences and counts that were detached by the catalog change.
        if (current.LastPlayed >= publishedAt && (!LastPlayed.HasValue || current.LastPlayed > LastPlayed))
            current = MergePlayback(current);
        if (output == null || output == Empty || output == this || output == current) return current;

        // A previously detached row can be reattached to either path. Only
        // prefer divergent MKV progress when it is demonstrably new playback.
        if (!(output.LastPlayed >= publishedAt))
            throw new IOException("Replacement already has conflicting user data");
        if (current.LastPlayed > output.LastPlayed) return current;
        if (current.LastPlayed == output.LastPlayed)
            throw new IOException("Conflicting playback updates during replacement");
        return current.MergePlayback(output);
    }

    private WatchState MergePlayback(WatchState playback) => playback with
        {
            Favorite = Favorite || playback.Favorite,
            Rating = playback.Rating ?? Rating,
            Count = Math.Max(Count, playback.Count),
            Audio = playback.Audio ?? Audio,
            Subtitle = playback.Subtitle ?? Subtitle
        };
}

internal static class Captions
{
    // No shell: first escape the movie option value, then escape that result for
    // the filter graph parser. Quoting just once breaks filenames like O'Brien.ts.
    public static string Escape(string path)
    {
        static string Layer(string value, string special) =>
            string.Concat(value.Select(c => special.Contains(c) || char.IsWhiteSpace(c) ? "\\" + c : c.ToString()));
        return Layer(Layer(path, "\\':"), "\\'[],;");
    }
}

internal sealed record Publication(long Id, Source Original, string Fingerprint, string Staged, long Bytes,
    string OutputHash, string? OriginalItemId = null)
{
    public string Final => Path.ChangeExtension(Original.Path, ".mkv");

    public async Task Restage(Source published, Func<bool> inDvrFolder,
        Func<CancellationToken, Task<bool>> busy, CancellationToken ct, Action? beforeMove = null)
    {
        if (published.Path != Final || Path.Exists(Staged) || await busy(ct))
            throw new IOException("Cannot safely hide the published MKV now");
        // Administrative disable must not prevent cleanup. Recheck both hashes,
        // the DVR boundary and the original staging name before moving anything.
        await CheckWhenIdle(published, () => true, inDvrFolder, busy, ct);
        beforeMove?.Invoke();
        if (await busy(ct) || Source.Inspect(Final) != published || Source.Inspect(Original.Path) != Original)
            throw new IOException("Recording changed or busy during rollback");
        ct.ThrowIfCancellationRequested();
        File.Move(Final, Staged);
    }

    // No database transaction or library lock spans the wait. A busy interval during
    // hashing invalidates this pass; start again with fresh metadata and both hashes.
    public async Task<Source> CheckWhenIdle(Source? published, Func<bool> enabled, Func<bool> inDvrFolder,
        Func<CancellationToken, Task<bool>> busy, CancellationToken ct, int pollMilliseconds = 15000)
    {
        var output = published?.Path ?? Staged;
        var expectedStage = Path.Combine(Path.GetDirectoryName(Original.Path)!,
            "." + Path.GetFileNameWithoutExtension(Original.Path) + ".compressed.mkv");
        if (Staged != expectedStage) throw new IOException("Unexpected staging path");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!enabled()) throw new IOException("Replacement disabled");
            if (await busy(ct))
            {
                await Task.Delay(pollMilliseconds, ct);
                continue;
            }
            if (!inDvrFolder() || Source.Inspect(Original.Path) != Original)
                throw new IOException("Source changed or outside DVR folder");
            var file = Source.Inspect(output);
            if (file == null || file.Size != Bytes || (published != null && file != published))
                throw new IOException("Verified output changed");
            var outputHash = await Replacement.Fingerprint(output, ct);
            var currentHash = await Replacement.Fingerprint(Original.Path, ct);
            if (await busy(ct)) continue;
            var refusal = Replacement.Refusal(enabled(), true, false, inDvrFolder(), Original,
                Source.Inspect(Original.Path), Fingerprint, currentHash, Source.Inspect(output) != file ||
                OutputHash != outputHash || (published == null && Path.Exists(Final)));
            if (refusal != null) throw new IOException(refusal);
            return file;
        }
    }
}

internal static class Replacement
{
    public static async Task<string> Fingerprint(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    public static string? PublishRefusal(bool enabled, bool verified, bool busy, bool inDvrFolder,
        Source expected, Source? current, bool destinationConflict)
    {
        if (!enabled) return "Replacement disabled";
        if (!verified) return "Output is not verified";
        if (busy) return "Playback or recording active";
        if (!inDvrFolder || !expected.Path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            return "Not a DVR transport stream";
        if (current != expected) return "Source changed since probing";
        return destinationConflict ? "Destination exists or no longer matches verified output" : null;
    }

    public static string? Refusal(bool enabled, bool verified, bool busy, bool inDvrFolder,
        Source expected, Source? current, string originalHash, string currentHash, bool destinationConflict)
    {
        if (string.IsNullOrEmpty(originalHash) || originalHash != currentHash)
            return "Source fingerprint changed since probing";
        return PublishRefusal(enabled, verified, busy, inDvrFolder, expected, current, destinationConflict);
    }
}
