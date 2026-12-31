using System.Globalization;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed record WorkerLoad(double Cpu, int? Gpu)
{
    public bool IsIdle(int cpuLimit, int gpuLimit) => Cpu <= cpuLimit && (Gpu == null || Gpu <= gpuLimit);

    public override string ToString() => $"CPU {Cpu:F1}%, " + (Gpu == null ? "GPU check disabled" : $"GPU {Gpu}%");

    // Use aggregate Linux CPU ticks (guest time is already included in user/nice).
    // Keep the highest GPU reading across all cards and both ends of the interval.
    public const string Script = """
        set -eu
        export LC_ALL=C
        sample() {
            head -n 1 /proc/stat
            [ "$cpu_only" = yes ] && return 0
            drm=no
            nvidia=no
            for card in /sys/class/drm/card[0-9]*; do
                case "${card##*/}" in *-*) continue ;; esac
                [ -d "$card/device" ] || continue
                drm=yes
                if [ "$(cat "$card/device/vendor" 2>/dev/null)" = 0x10de ]; then
                    nvidia=yes
                else
                    busy=$(cat "$card/device/gpu_busy_percent")
                    [ -n "$busy" ] || exit 1
                    echo "$busy"
                fi
            done
            if [ "$nvidia" = yes ] || [ -c /dev/nvidia0 ] || [ "$drm" = no ]; then
                usage=$(nvidia-smi --query-gpu=utilization.gpu,utilization.encoder,utilization.decoder --format=csv,noheader,nounits)
                [ -n "$usage" ] || exit 1
                printf '%s\n' "$usage"
            fi
        }
        cpu_only=$1
        sample
        sleep 2
        sample
        """;

    public static WorkerLoad? Parse(string output, bool cpuOnly = false)
    {
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (cpuOnly ? lines.Length != 2 : lines.Length < 4 || lines.Length % 2 != 0) return null;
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
        double cpu = 100 * (total - idle) / total;
        if (cpuOnly) return new WorkerLoad(cpu, null);
        int peak = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            if (i == half) continue;
            var engines = lines[i].Split(',', StringSplitOptions.TrimEntries);
            if (engines.Length is not (1 or 3)) return null;
            for (int j = 0; j < engines.Length; j++)
            {
                // NVIDIA may not expose a particular video engine. Require the
                // primary GPU reading and retain every supported video counter.
                if (j > 0 && engines[j] is "N/A" or "[N/A]") continue;
                if (!int.TryParse(engines[j], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                    value > 100) return null;
                peak = Math.Max(peak, value);
            }
        }
        return new WorkerLoad(cpu, peak);
    }
}
