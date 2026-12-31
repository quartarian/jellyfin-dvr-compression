using System.Globalization;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed record WorkerLoad(double Cpu, int Gpu)
{
    public bool IsIdle(int cpuLimit, int gpuLimit) => Cpu <= cpuLimit && Gpu <= gpuLimit;

    public override string ToString() => $"CPU {Cpu:F1}%, GPU {Gpu}%";

    // Use aggregate Linux CPU ticks (guest time is already included in user/nice).
    // Keep the highest GPU reading across all cards and both ends of the interval.
    public const string Script = """
        set -eu
        export LC_ALL=C
        sample() {
            head -n 1 /proc/stat
            for card in /sys/class/drm/card[0-9]*; do
                case "${card##*/}" in *-*) continue ;; esac
                [ -d "$card/device" ] || continue
                if [ -r "$card/device/gpu_busy_percent" ]; then
                    cat "$card/device/gpu_busy_percent"
                elif [ "$(cat "$card/device/vendor")" = 0x10de ]; then
                    command -v nvidia-smi >/dev/null || exit 1
                else
                    exit 1
                fi
            done
            if command -v nvidia-smi >/dev/null; then
                nvidia-smi --query-gpu=utilization.gpu --format=csv,noheader,nounits
            fi
        }
        sample
        sleep 2
        sample
        """;

    public static WorkerLoad? Parse(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 4 || lines.Length % 2 != 0) return null;
        int half = lines.Length / 2;
        var before = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var after = lines[half].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (before.Length < 9 || after.Length < 9 || before[0] != "cpu" || after[0] != "cpu") return null;

        double total = 0, idle = 0;
        for (int i = 1; i <= 8; i++)
        {
            if (!long.TryParse(before[i], NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                !long.TryParse(after[i], NumberStyles.None, CultureInfo.InvariantCulture, out var end) ||
                end < start) return null;
            total += end - start;
            if (i is 4 or 5) idle += end - start; // idle and iowait
        }
        if (total == 0) return null;
        int peak = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            if (i == half) continue;
            if (!int.TryParse(lines[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value > 100) return null;
            peak = Math.Max(peak, value);
        }
        return new WorkerLoad(100 * (total - idle) / total, peak);
    }
}
