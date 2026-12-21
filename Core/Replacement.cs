using System.Security.Cryptography;

namespace Jellyfin.Plugin.DvrCompression;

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
