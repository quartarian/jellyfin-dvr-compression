using System.Diagnostics;
using Xunit;

namespace Jellyfin.Plugin.DvrCompression;

public class LocalProcessTests
{
    [Theory]
    [InlineData("0-3", 2, "2,3")]
    [InlineData("0-1,5,8-9", 3, "5,8,9")]
    [InlineData("4,7", 1, "7")]
    [InlineData("6", 2, "6")]
    [InlineData("0-1,6", 16, "0,1,6")]
    public void LocalJobsShareTheSameAllowedCpus(string allowed, int threads, string expected) =>
        Assert.Equal(expected, LocalProcess.CpuList(allowed, threads));

    [Fact]
    public async Task LinuxChildInheritsNiceAndAffinityBeforeDoingWork()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string path = "O'Brien [1] $(false).ts";
        var start = LocalProcess.StartInfo("/bin/sh", ["-c",
            "cut -d' ' -f19 /proc/$$/stat; grep '^Cpus_allowed_list:' /proc/$$/status; echo \"$1\"",
            "fixture", path], 1);
        using var child = Process.Start(start)!;
        string output = await child.StandardOutput.ReadToEndAsync();
        string error = await child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        Assert.True(child.ExitCode == 0, error);
        var lines = output.Split('\n');
        Assert.Equal("19", lines[0]);
        if (File.Exists("/usr/bin/taskset"))
            Assert.Matches(@"^Cpus_allowed_list:\s*\d+$", lines[1]);
        Assert.Equal(path, lines[2]);
    }
}
