using System.Diagnostics;
using System.Globalization;

namespace Jellyfin.Plugin.DvrCompression;

internal static class LocalProcess
{
    // Set scheduling before exec so decoder, filter and x265 threads inherit it.
    // Use the same subset for all jobs, including simultaneous local SSH probes.
    public static ProcessStartInfo StartInfo(string executable, IEnumerable<string> arguments, int threads)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (OperatingSystem.IsLinux())
        {
            start.FileName = "/usr/bin/nice";
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add("19");
            start.ArgumentList.Add("--");
            if (File.Exists("/usr/bin/taskset"))
            {
                var allowed = File.ReadLines("/proc/self/status")
                    .First(line => line.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal));
                start.ArgumentList.Add("/usr/bin/taskset");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(CpuList(allowed.Split(':', 2)[1].Trim(), threads));
            }
            start.ArgumentList.Add(executable);
        }
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return start;
    }

    internal static string CpuList(string allowed, int threads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        var cpus = new List<int>();
        foreach (var range in allowed.Split(','))
        {
            var ends = range.Split('-', 2);
            int first = int.Parse(ends[0], CultureInfo.InvariantCulture);
            int last = int.Parse(ends[^1], CultureInfo.InvariantCulture);
            cpus.AddRange(Enumerable.Range(first, last - first + 1));
        }
        return string.Join(',', cpus.TakeLast(threads));
    }
}
