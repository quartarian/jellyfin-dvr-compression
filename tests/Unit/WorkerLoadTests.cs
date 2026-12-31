using Xunit;

namespace Jellyfin.Plugin.DvrCompression;

public class WorkerLoadTests
{
    private const string Before = "cpu  200 10 50 2000 20 10 5 2 100 2";
    private const string After = "cpu  202 11 52 2088 22 11 7 4 102 3";

    [Theory]
    [InlineData("0, 95, 0", 95)]
    [InlineData("0, N/A, 93", 93)]
    [InlineData("12, [N/A], N/A", 12)]
    [InlineData("0, 0, 101", null)]
    [InlineData("N/A, 0, 0", null)]
    [InlineData("0, 0", null)]
    public void NvidiaIncludesVideoEngines(string reading, int? expected)
    {
        var load = WorkerLoad.Parse($"{Before}\n2\n{reading}\n{After}\n0\n0, 0, 0");
        if (expected == null) Assert.Null(load);
        else Assert.Equal(expected, load!.Gpu);
    }

    [Fact]
    public void OnlyExplicitCpuOnlyWorkersAcceptMissingGpu()
    {
        string sample = $"{Before}\n{After}";
        Assert.Null(WorkerLoad.Parse(sample));
        var cpu = WorkerLoad.Parse(sample, cpuOnly: true);
        Assert.Equal(new WorkerLoad(10, null), cpu);
        Assert.True(cpu!.IsIdle(10, 0));
        Assert.False(cpu.IsIdle(9, 100));
        Assert.Null(WorkerLoad.Parse($"{Before}\n{Before}", cpuOnly: true));
        Assert.False(new Worker().CpuOnly);
    }

    [Fact]
    public void CpuUsesTickDeltasAndGpuUsesTheBusiestCardAcrossSamples()
    {
        var load = WorkerLoad.Parse($"{Before}\n10\n2\n{After}\n3\n8\n");
        Assert.Equal(new WorkerLoad(10, 10), load);
        Assert.True(load!.IsIdle(10, 10));
        Assert.False(load.IsIdle(9, 10));
        Assert.False(load.IsIdle(10, 9));
        Assert.False((load with { Cpu = 10.01 }).IsIdle(10, 10));
        Assert.Equal(95, WorkerLoad.Parse($"{Before}\n0\n{After}\n95")!.Gpu);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Before + "\n" + After)]
    [InlineData(Before + "\n0\n" + After)]
    [InlineData(Before + "\n0\n" + After + "\nN/A")]
    [InlineData(Before + "\n0\n" + After + "\n101")]
    [InlineData(Before + "\n-1\n" + After + "\n0")]
    [InlineData(Before + "\n0\n" + Before + "\n0")]
    [InlineData(After + "\n0\n" + Before + "\n0")]
    [InlineData("cpu 0 1\n0\n" + After + "\n0")]
    [InlineData("cpu a 1 0 0 0 0 0 0\n0\n" + After + "\n0")]
    public void MissingOrInvalidReadingsCannotQualifyAsIdle(string text) =>
        Assert.Null(WorkerLoad.Parse(text));

    [Fact]
    public async Task BusyWorkersStayOnlineAndFreeSlotsShareAFreshReading()
    {
        var first = new Worker { Name = "a", Enabled = true, MaxJobs = 3 };
        var second = new Worker { Name = "b", Enabled = true };
        var policy = new WorkerPolicy();
        var now = DateTimeOffset.UnixEpoch;
        var checks = new List<string>();
        Task<Assignment[]> Ready(bool firstIdle, bool secondIdle) =>
            WorkerPolicy.ReadySlots(policy.Available([first, second], _ => true, new HashSet<string>(), now, 0), w =>
            {
                checks.Add(w.Name);
                return Task.FromResult(w == first ? firstIdle : secondIdle);
            });

        Assert.Empty(await Ready(false, false));
        Assert.Equal(new[] { "a", "b" }, checks);
        now = now.AddDays(1);
        Assert.Equal("b", Assert.Single(await Ready(false, true)).Name);
        Assert.Equal(new[] { "a#1", "a#2", "a#3", "b" }, (await Ready(true, true)).Select(s => s.Name));
        Assert.Equal(6, checks.Count);
        var fallback = policy.Available([first, second], _ => false, new HashSet<string>(), now, 0);
        Assert.Equal("local", Assert.Single(await WorkerPolicy.ReadySlots(fallback,
            _ => throw new InvalidOperationException("Local job requested SSH readings"))).Name);
    }
}
