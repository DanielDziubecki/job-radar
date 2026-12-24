using System.Globalization;
using JobRadar.Core.Database;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Grounding;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Market;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Telemetry;
using JobRadar.Worker.BoardCheck;
using JobRadar.Worker.Cv;
using JobRadar.Worker.Evals;
using JobRadar.Worker.Ingestion;
using JobRadar.Worker.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;

namespace JobRadar.Worker;

/// <summary>Builds and runs the worker host, shared by <c>Program</c> and the tests.</summary>
public static class WorkerHost
{
    /// <summary>
    /// Creates a host builder with the worker's options and hosted services registered. The daily pipeline scheduler
    /// (<see cref="PipelineHostedService"/>) is the only daily job scheduler; the run-now service
    /// (<see cref="RunNowService"/>) runs a source the owner asked to run now, under the same run lock, and the CV
    /// tailoring queue consumer (<see cref="CvTailoringHostedService"/>) runs beside them, independently of the daily schedule.
    /// </summary>
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        AddPipelineServices(builder);
        builder.Services.AddHostedService<HeartbeatService>();
        builder.Services.AddHostedService<PipelineHostedService>();
        builder.Services.AddHostedService<RunNowService>();
        builder.Services.AddHostedService<CvTailoringHostedService>();
        return builder;
    }

    /// <summary>
    /// Everything a daily pipeline run needs (options, telemetry, the private-data guard, the database, every stage, the
    /// pipeline and the run gate), without the worker's own hosted services.
    /// </summary>
    private static void AddPipelineServices(HostApplicationBuilder builder, bool fixtureOnly = false)
    {
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IValidateOptions<WorkerOptions>, WorkerOptionsValidator>();
        builder.Services.AddOptions<WorkerOptions>()
            .Bind(builder.Configuration.GetSection(WorkerOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddJobRadarTelemetry(TelemetryServiceCollectionExtensions.WorkerServiceName);
        // Evaluated per run and per call; profile.md is read only by an open run that needs it, never at startup.
        builder.Services.AddJobRadarPrivateDataGuard();
        builder.Services.AddJobRadarProfile(builder.Configuration);
        builder.Services.AddJobRadarDatabase();

        // The worker serves no /health, so its connections keep the driver's logs (parameter logging stays off).
        builder.Services.Replace(ServiceDescriptor.Singleton<IDbConnectionFactory>(provider =>
            NpgsqlConnectionFactory.WithDriverLogging(
                provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<ILoggerFactory>())));
        builder.Services.AddJobRadarIngestion(builder.Configuration, fixtureOnly);
        builder.Services.AddJobRadarLlm(builder.Configuration);
        builder.Services.AddJobRadarExtraction(builder.Configuration);
        builder.Services.AddJobRadarDeduplication(builder.Configuration);
        builder.Services.AddJobRadarRanking(builder.Configuration);
        builder.Services.AddJobRadarDigest(builder.Configuration);
        builder.Services.AddJobRadarPipeline(builder.Configuration);
        builder.Services.TryAddSingleton<IPipelineRunGate, PostgresPipelineRunGate>();
    }

    /// <summary>Every console log line goes to stderr, so a command's stdout holds only its report.</summary>
    private static void LogToStandardError(HostApplicationBuilder builder) =>
        builder.Services.Configure<ConsoleLoggerOptions>(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

    /// <summary>
    /// Runs the worker and returns the process exit code. With <c>migrate</c> as the first argument
    /// it applies the database migrations and exits (0 on success); with <c>revert-script</c> it prints the SQL that
    /// reverts them (0 printed, 2 unknown migration); with <c>cost-project</c> it projects the
    /// worst-case monthly LLM cost and records an approval (0 approved, 2 not approved, 1 failed); with
    /// <c>push-prompts</c> it uploads the embedded prompts to Langfuse (0 pushed, 2 no keys, 1 failed); with
    /// <c>eval extraction</c> it runs the extraction eval, with <c>eval ranking</c> the ranking eval and with
    /// <c>eval criteria-judge</c> the criteria-judge eval (0 thresholds met, 1 below or a false drop, 2 refused,
    /// 3 operational failure); with <c>eval-market</c> it scores the market-question set through the registered question service
    /// (0 thresholds met, 2 below, 1 cannot run); with <c>board-check</c> it runs the board setup on every address of a
    /// data file and prints a result table (0 all ok, 1 a mismatch or a board not reached, 2 refused); otherwise it runs the scheduled jobs until stopped. Plain startup
    /// never applies migrations.
    /// </summary>
    public static Task<int> RunAsync(string[] args, Action<HostApplicationBuilder>? configure = null) =>
        RunAsync(args, configure, evalConfigPath: null);

    /// <summary>
    /// Like <see cref="RunAsync(string[], Action{HostApplicationBuilder}?)"/>; <paramref name="evalConfigPath"/> replaces
    /// the tracked eval config for <c>eval ranking</c> (tests only: the command line never chooses the config, so a run
    /// cannot lower its own gate).
    /// </summary>
    internal static async Task<int> RunAsync(string[] args, Action<HostApplicationBuilder>? configure, string? evalConfigPath)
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

        if (args.Length > 0 && args[0] == RevertScriptCommand.Name)
        {
            return await RevertScriptCommand.RunAsync(args[1..], Console.Out, Console.Error).ConfigureAwait(false);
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

        if (args.Length > 0 && args[0] == PushPromptsCommand.Name)
        {
            var builder = Host.CreateApplicationBuilder(args[1..]);
            builder.Services.AddJobRadarPrompts(builder.Configuration);

            // Content-free stdout as in the scheduled worker, with no scheduler, no database and no exporters.
            builder.Services.AddJobRadarContentFreeConsole();
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await PushPromptsCommand.RunAsync(host.Services, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == EvalMarketCommand.Name)
        {
            var builder = Host.CreateApplicationBuilder(args[1..]);
            builder.Services.AddJobRadarDatabase();
            builder.Services.AddJobRadarMarketQuestions(builder.Configuration);

            // Content-free stdout as in the scheduled worker, with no scheduler and no exporters;
            // stdout holds only the eval's score lines, so every log line goes to stderr.
            builder.Services.AddJobRadarContentFreeConsole();
            LogToStandardError(builder);
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await EvalMarketCommand.RunAsync(host.Services, Console.Out, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == EvalGroundingCommand.Name)
        {
            var builder = Host.CreateApplicationBuilder(args[1..]);
            builder.Services.AddJobRadarTelemetry(TelemetryServiceCollectionExtensions.WorkerServiceName);
            builder.Services.AddJobRadarLlm(builder.Configuration);
            builder.Services.AddJobRadarPrompts(builder.Configuration);
            builder.Services.AddJobRadarGroundingEval();
            builder.Services.AddJobRadarGroundingEvalScores();

            // Content-free telemetry and stdout; stdout holds only the eval's lines, so every log line goes to stderr.
            LogToStandardError(builder);
            configure?.Invoke(builder);
            using var host = builder.Build();
            // The host is never started: resolving the tracer provider records and exports the grounding-eval span,
            // and disposing the host flushes it.
            _ = host.Services.GetRequiredService<TracerProvider>();
            return await EvalGroundingCommand.RunAsync(host.Services, Console.Out, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == BoardCheckCommand.Name)
        {
            // The arguments and the data file are parsed and refused before any host is built, so no argument ever
            // reaches host configuration.
            var arguments = BoardCheckCommand.Parse(args[1..]);
            if (arguments.RefusalReason is { } reason)
            {
                await Console.Out.WriteLineAsync("refused=" + reason).ConfigureAwait(false);
                return BoardCheckCommand.Refused;
            }

            // The setup of /sources with the app's fetcher, user agent and pacing: no database, no hosted services,
            // no scheduler and no exporters; stdout holds only the table, so every log line goes to stderr.
            var builder = Host.CreateApplicationBuilder([]);
            builder.Services.AddOptions<IngestionOptions>().Bind(builder.Configuration.GetSection(IngestionOptions.SectionName));
            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.TryAddSingleton<TelemetryHostResolver>();
            builder.Services.TryAddSingleton<PublicSourceFetcherFactory>();
            builder.Services.AddJobRadarLlm(builder.Configuration);
            builder.Services.AddJobRadarPrompts(builder.Configuration);
            builder.Services.AddJobRadarBoardSetupService();
            builder.Services.AddJobRadarContentFreeConsole();
            LogToStandardError(builder);
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await BoardCheckCommand.RunAsync(host.Services, arguments, Console.Out, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == RunPipelineCommand.Name)
        {
            var arguments = RunPipelineCommand.Parse(args[1..]);
            var builder = Host.CreateApplicationBuilder([]);
            AddPipelineServices(builder, fixtureOnly: true);
            LogToStandardError(builder);
            configure?.Invoke(builder);
            using var host = builder.Build();
            // This host is never started, so the tracer provider is resolved here: without it no rehearsal span is
            // recorded or exported, and an empty Langfuse canary search would prove nothing. Disposing the host
            // flushes and shuts down the export processors, without ever starting the scheduler.
            _ = host.Services.GetRequiredService<TracerProvider>();
            return await RunPipelineCommand.RunAsync(host.Services, arguments, Console.Out, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 1 && args[0] == EvalExtractionCommand.Name && args[1] == EvalCriteriaJudgeCommand.Subcommand)
        {
            return await RunEvalCriteriaJudgeAsync(args[1..], configure, evalConfigPath).ConfigureAwait(false);
        }

        if (args.Length > 1 && args[0] == EvalExtractionCommand.Name && args[1] == EvalRankingCommand.Subcommand)
        {
            return await RunEvalRankingAsync(args[1..], configure, evalConfigPath).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == EvalExtractionCommand.Name)
        {
            // The whole invocation is parsed and refused before any host is built, so no argument ever reaches
            // host configuration. A valid run gets an isolated host with only the two documented settings added.
            EvalExtractionCommand.Arguments arguments;
            try
            {
                arguments = EvalExtractionCommand.Parse(args[1..]);
            }
            catch (Exception exception)
            {
                // An I/O failure reading the dataset, prompt or config before the host exists: exit 3 with a
                // type-only diagnostic, never a runtime crash carrying a local path.
                await Console.Out.WriteLineAsync("status=failed").ConfigureAwait(false);
                await Console.Error.WriteLineAsync("Eval extraction failed (" + exception.GetType().Name + ")").ConfigureAwait(false);
                return EvalExtractionCommand.OperationalFailure;
            }

            if (!arguments.Valid)
            {
                await Console.Out.WriteLineAsync("refused=" + arguments.RefusalReason).ConfigureAwait(false);
                return EvalExtractionCommand.Refused;
            }

            var builder = Host.CreateApplicationBuilder([]);
            builder.Services.AddJobRadarLlm(builder.Configuration);
            builder.Services.AddJobRadarContentFreeConsole();
            LogToStandardError(builder);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LlmOptions.StepModelSetting(LlmSteps.Extraction)] = arguments.Model,
                [ExtractionOptions.SectionName + ":" + nameof(ExtractionOptions.MaxAttempts)] =
                    arguments.MaxAttempts.ToString(CultureInfo.InvariantCulture),
            });
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await EvalExtractionCommand.RunAsync(host.Services, arguments, Console.Out, CancellationToken.None).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0] == SchedulerCommand.Name)
        {
            // Exactly one action: anything after it is refused as bad arguments, never read as host configuration.
            var builder = Host.CreateApplicationBuilder([]);
            builder.Services.AddJobRadarDatabase();
            builder.Services.TryAddSingleton<IPipelineRunGate, PostgresPipelineRunGate>();
            builder.Services.AddJobRadarContentFreeConsole();
            LogToStandardError(builder);
            configure?.Invoke(builder);
            using var host = builder.Build();
            return await SchedulerCommand.RunAsync(host.Services, args.Length == 2 ? args[1] : null, Console.Out, CancellationToken.None).ConfigureAwait(false);
        }

        var workerBuilder = CreateBuilder(args);
        configure?.Invoke(workerBuilder);
        using var workerHost = workerBuilder.Build();
        await workerHost.RunAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// <c>eval criteria-judge</c>: the dataset and the eval config are parsed and refused before any host is built. A
    /// valid run gets an isolated host with the source-filter parser and the criteria judge; it reads
    /// <c>Criteria:DropProbability</c> from that host's configuration.
    /// </summary>
    private static async Task<int> RunEvalCriteriaJudgeAsync(string[] args, Action<HostApplicationBuilder>? configure, string? evalConfigPath)
    {
        EvalCriteriaJudgeCommand.Arguments arguments;
        try
        {
            arguments = EvalCriteriaJudgeCommand.Parse(args, evalConfigPath);
        }
        catch (Exception exception)
        {
            // An I/O failure reading the dataset or config before the host exists: exit 3 with a type-only diagnostic.
            await Console.Out.WriteLineAsync("status=failed").ConfigureAwait(false);
            await Console.Error.WriteLineAsync("Eval criteria-judge failed (" + exception.GetType().Name + ")").ConfigureAwait(false);
            return EvalExtractionCommand.OperationalFailure;
        }

        if (!arguments.Valid)
        {
            await Console.Out.WriteLineAsync("refused=" + arguments.RefusalReason).ConfigureAwait(false);
            return EvalExtractionCommand.Refused;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Services.AddJobRadarLlm(builder.Configuration);
        builder.Services.AddJobRadarPrompts(builder.Configuration);
        builder.Services.AddJobRadarSourceFilter();
        builder.Services.AddJobRadarContentFreeConsole();
        LogToStandardError(builder);
        configure?.Invoke(builder);
        using var host = builder.Build();
        return await EvalCriteriaJudgeCommand.RunAsync(host.Services, arguments, Console.Out, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>eval ranking</c>: the whole invocation is parsed and refused before any host is built, so no argument ever
    /// reaches host configuration. A valid run gets an isolated host with only the three model settings added.
    /// </summary>
    private static async Task<int> RunEvalRankingAsync(string[] args, Action<HostApplicationBuilder>? configure, string? evalConfigPath)
    {
        EvalRankingCommand.Arguments arguments;
        try
        {
            arguments = EvalRankingCommand.Parse(args, evalConfigPath);
        }
        catch (Exception exception)
        {
            // An I/O failure reading the dataset, profile, prompt or config before the host exists: exit 3 with a
            // type-only diagnostic, never a runtime crash carrying a local path.
            await Console.Out.WriteLineAsync("status=failed").ConfigureAwait(false);
            await Console.Error.WriteLineAsync("Eval ranking failed (" + exception.GetType().Name + ")").ConfigureAwait(false);
            return EvalExtractionCommand.OperationalFailure;
        }

        if (!arguments.Valid)
        {
            await Console.Out.WriteLineAsync("refused=" + arguments.RefusalReason).ConfigureAwait(false);
            return EvalExtractionCommand.Refused;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Services.AddJobRadarLlm(builder.Configuration);
        builder.Services.AddJobRadarContentFreeConsole();
        LogToStandardError(builder);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [LlmOptions.StepModelSetting(LlmSteps.Screening)] = arguments.ScreeningModel,
            [LlmOptions.StepModelSetting(LlmSteps.Ranking)] = arguments.RankingModel,
            [LlmOptions.EmbeddingModelSetting] = arguments.EmbeddingModel,
        });
        configure?.Invoke(builder);
        using var host = builder.Build();
        return await EvalRankingCommand.RunAsync(host.Services, arguments, Console.Out, CancellationToken.None).ConfigureAwait(false);
    }
}
