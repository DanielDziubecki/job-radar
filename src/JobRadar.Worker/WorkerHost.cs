using JobRadar.Core.Database;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Telemetry;
using JobRadar.Worker.Ingestion;
using JobRadar.Worker.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker;

/// <summary>Builds and runs the worker host, shared by <c>Program</c> and the tests.</summary>
public static class WorkerHost
{
    /// <summary>
    /// Creates a host builder with the worker's options and hosted services registered. The daily pipeline scheduler
    /// (<see cref="PipelineHostedService"/>) is the only job scheduler.
    /// </summary>
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IValidateOptions<WorkerOptions>, WorkerOptionsValidator>();
        builder.Services.AddOptions<WorkerOptions>()
            .Bind(builder.Configuration.GetSection(WorkerOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddJobRadarTelemetry(TelemetryServiceCollectionExtensions.WorkerServiceName);
        // Evaluated per run and per call; profile.md is read only by an open run that needs it, never at startup.
        builder.Services.AddJobRadarPrivateDataGuard();
        builder.Services.AddJobRadarProfile(builder.Configuration);
        builder.Services.AddHostedService<HeartbeatService>();
        builder.Services.AddJobRadarDatabase();

        // The worker serves no /health, so its connections keep the driver's logs (parameter logging stays off).
        builder.Services.Replace(ServiceDescriptor.Singleton<IDbConnectionFactory>(provider =>
            NpgsqlConnectionFactory.WithDriverLogging(
                provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<ILoggerFactory>())));
        builder.Services.AddJobRadarIngestion(builder.Configuration);
        builder.Services.AddJobRadarLlm(builder.Configuration);
        builder.Services.AddJobRadarExtraction(builder.Configuration);
        builder.Services.AddJobRadarDeduplication(builder.Configuration);
        builder.Services.AddJobRadarRanking(builder.Configuration);
        builder.Services.AddJobRadarDigest(builder.Configuration);
        builder.Services.AddJobRadarPipeline(builder.Configuration);
        builder.Services.AddHostedService<PipelineHostedService>();
        return builder;
    }

    /// <summary>
    /// Runs the worker and returns the process exit code. With <c>migrate</c> as the first argument
    /// it applies the database migrations and exits (0 on success); with <c>cost-project</c> it projects the
    /// worst-case monthly LLM cost and records an approval (0 approved, 2 not approved, 1 failed); otherwise it runs
    /// the scheduled jobs until stopped. Plain startup never applies migrations.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, Action<HostApplicationBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length > 0 && args[0] == MigrateCommand.Name)
        {
            // MigrateCommand resolves only OfferDbContext (EF Core's UseNpgsql) and never IDbConnectionFactory, so this
            // host needs no WithDriverLogging override: the factory AddJobRadarDatabase registers is unused here.
            var builder = Host.CreateApplicationBuilder(args[1..]);
            builder.Services.AddJobRadarDatabase();
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await MigrateCommand.RunAsync(host.Services, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == CostProjectCommand.Name)
        {
            var builder = Host.CreateApplicationBuilder(args[1..]);
            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.AddJobRadarDatabase();

            // Content-free stdout as in the scheduled worker (EF Core and Npgsql log exception messages and SQL on a
            // database failure), with no scheduler and no exporters.
            builder.Services.AddJobRadarContentFreeConsole();
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await CostProjectCommand.RunAsync(host.Services, CancellationToken.None).ConfigureAwait(false);
        }

        var workerBuilder = CreateBuilder(args);
        configure?.Invoke(workerBuilder);
        using var workerHost = workerBuilder.Build();
        await workerHost.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
