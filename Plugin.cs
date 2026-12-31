using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DvrCompression;

public sealed class CompressionConfig : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public bool ReplaceOriginals { get; set; }
    public DateTime? CompressRecordedAfter { get; set; }
    public int DelayHours { get; set; } = 24;
    public int HealthTimeoutHours { get; set; } = 72;
    public int LocalFallbackHours { get; set; } = 12;
    public int LocalThreads { get; set; } = 2;
    public bool WorkerLoadCheckEnabled { get; set; } = true;
    private int _workerCpuLimit = 10, _workerGpuLimit = 10;
    public int WorkerCpuLimit
    {
        get => _workerCpuLimit;
        set => _workerCpuLimit = Math.Clamp(value, 0, 100);
    }
    public int WorkerGpuLimit
    {
        get => _workerGpuLimit;
        set => _workerGpuLimit = Math.Clamp(value, 0, 100);
    }
    internal bool CanDispatch(WorkerLoad? load) =>
        !WorkerLoadCheckEnabled || load?.IsIdle(WorkerCpuLimit, WorkerGpuLimit) == true;
    public List<Worker> Workers { get; set; } = [];
}

public sealed class Plugin : BasePlugin<CompressionConfig>, IHasWebPages
{
    internal static Plugin? Instance { get; private set; }

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        // Anchor the window at installation, even if compression is enabled much later.
        if (Configuration.CompressRecordedAfter is not { Kind: DateTimeKind.Utc })
        {
            Configuration.CompressRecordedAfter = RecordingWindow.Cutoff(Configuration.CompressRecordedAfter, DateTime.UtcNow);
            SaveConfiguration();
        }
        Instance = this;
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        var settings = (CompressionConfig)configuration;
        settings.CompressRecordedAfter = RecordingWindow.Cutoff(
            settings.CompressRecordedAfter ?? Configuration.CompressRecordedAfter, DateTime.UtcNow);
        base.UpdateConfiguration(settings);
    }
    public override string Name => "DVR Compression";
    public override Guid Id => new("2c1aa690-6c8c-4b9a-8bdd-cd2ff573bb49");
    public override string Description => "Compress DVR recordings locally or over SSH, with optional verified replacement.";

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "DvrCompression", DisplayName = Name, MenuIcon = "compress", EnableInMainMenu = true,
            EmbeddedResourcePath = "Jellyfin.Plugin.DvrCompression.dashboard.html"
        }
    ];
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton(sp => new Jobs(Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath,
            "dvr-compression", "jobs.db")));
        services.AddHostedService<CompressionService>();
        services.AddSingleton<RemoteEncoder>();
        services.AddSingleton<LibraryReplacement>();
    }
}

[ApiController]
[Route("DvrCompression")]
[Authorize(Policy = MediaBrowser.Common.Api.Policies.RequiresElevation)]
public sealed class CompressionController(IServiceProvider services) : ControllerBase
{
    [HttpPost("Workers/Test")]
    public async Task<IActionResult> TestWorker([FromBody] Worker worker, CancellationToken ct,
        [FromQuery] bool? checkLoad = null)
    {
        Response.Headers.CacheControl = "no-store";
        var remote = services.GetRequiredService<RemoteEncoder>();
        var test = await remote.Test(worker, ct);
        if (test.Reachable && (checkLoad ?? Plugin.Instance!.Configuration.WorkerLoadCheckEnabled))
            test = test with { Load = await remote.MeasureLoad(worker, ct) };
        return Ok(test);
    }

    [HttpPost("Workers/Throughput")]
    public async Task<IActionResult> BenchmarkWorker([FromBody] Worker worker, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("DVR_COMPRESSION_BENCHMARK") != "1") return NotFound();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        return Ok(await services.GetRequiredService<RemoteEncoder>().Benchmark(worker, timeout.Token));
    }

    [HttpGet("Jobs")]
    public IActionResult GetJobs()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(services.GetRequiredService<Jobs>().Recent());
    }

    [HttpPost("Jobs/{id:long}/Skip")]
    public IActionResult Skip(long id) =>
        services.GetRequiredService<Jobs>().Skip(id) ? NoContent() : Conflict("Job is no longer queued");

    [HttpPost("Jobs/{id:long}/Retry")]
    public IActionResult Retry(long id) =>
        services.GetRequiredService<Jobs>().Retry(id) ? NoContent() : Conflict("Job is not failed or skipped");

    [HttpGet("SavedBytes")]
    public IActionResult GetSavedBytes()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(services.GetRequiredService<Jobs>().SavedBytes());
    }
}
