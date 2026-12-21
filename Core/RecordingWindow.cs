using System.Text.Json;

namespace Jellyfin.Plugin.DvrCompression;

internal static class RecordingWindow
{
    // DVR dates without an explicit offset are UTC, not the server's local time.
    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    public static DateTime Cutoff(DateTime? configured, DateTime now) => Utc(configured ?? now);

    public static DateTime End(JsonElement timer, long mtime) =>
        timer.TryGetProperty("EndDate", out var date) && date.ValueKind == JsonValueKind.String &&
        date.TryGetDateTime(out var end) && end != default
            ? Utc(end) : new DateTime(mtime, DateTimeKind.Utc);

    public static bool Includes(DateTime end, DateTime cutoff) => end >= cutoff;
}
