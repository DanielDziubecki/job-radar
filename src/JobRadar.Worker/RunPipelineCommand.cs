using System.Globalization;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using JobRadar.Worker.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker;

/// <summary>
/// The <c>run-pipeline [--rehearsal] [--preview] [--batch &lt;id&gt;]</c> command: runs the daily pipeline once under the
/// run lock it shares with the scheduler (whatever the paused flag says) and prints a content-free key=value report on
/// stdout. <c>--rehearsal</c> first ingests a fresh rehearsal batch (<see cref="RehearsalBatch"/>) from the fixture folder
/// and publishes only that batch; <c>--batch &lt;id&gt;</c> publishes only an earlier batch, ingesting nothing; and
/// <c>--preview</c> ranks and selects but records no digest; a rehearsal preview also names each top-N offer's company
/// (<c>preview_offer_companies</c>, in <c>preview_offer_ids</c> order) so the staging check reads the exact Company filter
/// value from the report. Every run reports its ranking input mode (<c>input_mode</c>,
/// cv/fallback, or none when Ranking did not complete) and its hard-filter rejections before scoring
/// (<c>hard_filter_rejections</c> count and <c>hard_filter_rejection_ids</c>), the staging check's evidence (#72).
/// <c>--rehearsal</c> and <c>--batch</c> refuse (exit 2,
/// <c>refused=guard_closed</c>) before any database query while the private-data guard is closed; <c>--rehearsal</c> also
/// refuses (<c>refused=folder_missing</c>) when <see cref="FixtureDirectorySetting"/> is blank or missing. Exits 0 when no
/// stage failed and 1 on a failed stage or an operational failure; logs go to stderr with exception types only.
/// </summary>
internal static partial class RunPipelineCommand
{
    public const string Name = "run-pipeline";

    /// <summary>The fixture folder the rehearsal reads its templates from.</summary>
    public const string FixtureDirectorySetting = "Ingestion:Sources:fixture:Directory";

    public const int Succeeded = 0;

    public const int Failed = 1;

    public const int Refused = 2;

    private const string LoggerCategory = "JobRadar.Worker." + nameof(RunPipelineCommand);

    /// <summary>The command's options, parsed from its arguments; any other argument makes them invalid.</summary>
    internal sealed record Arguments(bool Rehearsal, bool Preview, string? Batch, bool Valid);

    public static Arguments Parse(string[] args)
    {
        bool rehearsal = false, preview = false, valid = true;
        string? batch = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--rehearsal":
                    valid &= !rehearsal;
                    rehearsal = true;
                    break;
                case "--preview":
                    valid &= !preview;
                    preview = true;
                    break;
                case "--batch":
                    valid &= batch is null && i + 1 < args.Length && RehearsalBatch.IsValidId(args[i + 1]);
                    batch = i + 1 < args.Length ? args[++i] : string.Empty;
                    break;
                default:
                    // A misspelled flag must never turn a preview into a publishing run.
                    valid = false;
                    break;
            }
        }

        valid &= !(rehearsal && batch is not null);
        return new Arguments(rehearsal, preview, batch, valid);
    }

    public static async Task<int> RunAsync(IServiceProvider services, Arguments arguments, TextWriter stdout, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        if (!arguments.Valid)
        {
            LogBadArguments(logger);
            await stdout.WriteLineAsync("refused=bad_arguments").ConfigureAwait(false);
            return Refused;
        }

        var runId = Guid.NewGuid();
        try
        {
            var batchMode = arguments.Rehearsal || arguments.Batch is not null;

            // Before any query: a closed guard reads and writes nothing.
            if (batchMode && !await GuardOpenAsync(services).ConfigureAwait(false))
            {
                return await RefuseAsync(logger, stdout, FixtureOfferSource.GuardClosedReason).ConfigureAwait(false);
            }

            var directory = services.GetRequiredService<IConfiguration>()[FixtureDirectorySetting];
            if (arguments.Rehearsal && (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)))
            {
                return await RefuseAsync(logger, stdout, FixtureOfferSource.FolderMissingReason).ConfigureAwait(false);
            }

            // This host never starts: validate Fixture-only settings before taking the gate or ingesting a batch.
            _ = services.GetRequiredService<IOptions<IngestionOptions>>().Value;
            var gate = services.GetRequiredService<IPipelineRunGate>();
            var time = services.GetRequiredService<TimeProvider>();
            var lease = await gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                // The wait for the lock has no limit: the guard may have closed meanwhile, so it is checked again.
                if (batchMode && !await GuardOpenAsync(services).ConfigureAwait(false))
                {
                    return await RefuseAsync(logger, stdout, FixtureOfferSource.GuardClosedReason).ConfigureAwait(false);
                }

                var batch = arguments.Batch;
                if (arguments.Rehearsal)
                {
                    batch = RehearsalBatch.NewId();
                    await using var scope = services.CreateAsyncScope();
                    var stored = await RehearsalBatch.IngestAsync(
                        scope.ServiceProvider.GetRequiredService<IRawOfferStore>(), directory!, batch, time, cancellationToken).ConfigureAwait(false);
                    LogRehearsalIngested(logger, runId, batch, stored);
                }

                var summary = await services.GetRequiredService<IDailyPipeline>()
                    .RunAsync(Deadline(services, time), new PipelineRunOptions(arguments.Preview, batch), cancellationToken)
                    .ConfigureAwait(false);
                var failed = summary.Stages.Any(s => s.Status == PipelineStageStatus.Failed);
                var report = new List<string>
                {
                    $"run_id={runId}",
                    "digest_id=" + (summary.DigestId?.ToString(CultureInfo.InvariantCulture) ?? "none"),
                    "fixture=" + (arguments.Rehearsal ? "rehearsal" : summary.Fixture),
                };
                if (batch is not null)
                {
                    await using var scope = services.CreateAsyncScope();
                    var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
                    // The counts read digest history: refused (a failed run) if the guard closed during the run.
                    services.GetRequiredService<PrivateDataGuard>().EnsureOpenFor(context);
                    var counts = await RehearsalBatch.CountAsync(
                        context,
                        batch,
                        services.GetRequiredService<LlmOptions>().EmbeddingModel,
                        summary.DigestId,
                        cancellationToken).ConfigureAwait(false);
                    report.Add($"rehearsal_id={batch}");
                    report.Add(string.Create(CultureInfo.InvariantCulture, $"batch_offers={counts.Offers}"));
                    report.Add(string.Create(CultureInfo.InvariantCulture, $"batch_embedded={counts.Embedded}"));
                    report.Add(string.Create(CultureInfo.InvariantCulture, $"batch_new_groups={counts.NewGroups}"));
                }

                report.Add("input_mode=" + (summary.RankingInputMode is { } mode
                    ? mode == RankingInputMode.CvBacked ? "cv" : "fallback"
                    : "none"));
                report.Add("hard_filter_rejections=" + summary.HardFilterRejections.Count.ToString(CultureInfo.InvariantCulture));
                report.Add("hard_filter_rejection_ids=" + string.Join(',', summary.HardFilterRejections.OfferIds.Select(id => id.ToString(CultureInfo.InvariantCulture))));

                if (arguments.Preview)
                {
                    report.Add("preview_offer_ids=" + string.Join(',', summary.PreviewOfferIds.Select(id => id.ToString(CultureInfo.InvariantCulture))));
                    if (arguments.Rehearsal)
                    {
                        // The staging check saves a Company filter for one chosen id, so the rehearsal preview (synthetic
                        // offers only) names each top-N offer's company beside the ids, in the same order: the operator
                        // reads the exact filter value from the report, with no database lookup.
                        var previewIds = summary.PreviewOfferIds.ToList();
                        await using var scope = services.CreateAsyncScope();
                        var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
                        services.GetRequiredService<PrivateDataGuard>().EnsureOpenFor(context);
                        var companies = await context.Offers
                            .Where(o => previewIds.Contains(o.Id))
                            .Select(o => new { o.Id, o.Company })
                            .ToListAsync(cancellationToken).ConfigureAwait(false);
                        var byId = companies.ToDictionary(o => o.Id, o => o.Company ?? string.Empty);
                        report.Add("preview_offer_companies=" + string.Join(',', previewIds.Select(id => byId.TryGetValue(id, out var company) ? company : string.Empty)));
                    }
                }

                report.Add("status=" + (failed ? "failed" : "succeeded"));
                foreach (var line in report)
                {
                    await stdout.WriteLineAsync(line).ConfigureAwait(false);
                }

                return failed ? Failed : Succeeded;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, runId, exception.GetType().Name);
            await stdout.WriteLineAsync($"run_id={runId}").ConfigureAwait(false);
            await stdout.WriteLineAsync("status=failed").ConfigureAwait(false);
            return Failed;
        }
    }

    /// <summary>
    /// True when the guard is open for the database a resolved context would use (in local Development that database must
    /// be local). Resolving the context runs no query.
    /// </summary>
    private static async Task<bool> GuardOpenAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        try
        {
            services.GetRequiredService<PrivateDataGuard>().EnsureOpenFor(scope.ServiceProvider.GetRequiredService<OfferDbContext>());
            return true;
        }
        catch (PrivateDataLockedException)
        {
            return false;
        }
    }

    private static async Task<int> RefuseAsync(ILogger logger, TextWriter stdout, string reason)
    {
        LogRefused(logger, reason);
        await stdout.WriteLineAsync("refused=" + reason).ConfigureAwait(false);
        return Refused;
    }

    /// <summary>Today's configured deadline in the pipeline's time zone, as a scheduled run on this date would get it.</summary>
    private static DateTimeOffset Deadline(IServiceProvider services, TimeProvider time)
    {
        var options = services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        var zone = options.ResolveTimeZone();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
        return DailySchedule.Deadline(today, options.RunAt, options.Deadline, zone);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "run-pipeline refused: invalid arguments (usage: run-pipeline [--rehearsal | --batch <12 hex id>] [--preview])")]
    private static partial void LogBadArguments(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "run-pipeline refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "run-pipeline {RunId}: rehearsal batch {RehearsalId} ingested {Offers} offers")]
    private static partial void LogRehearsalIngested(ILogger logger, Guid runId, string rehearsalId, int offers);

    [LoggerMessage(Level = LogLevel.Error, Message = "run-pipeline {RunId} failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, Guid runId, string exceptionType);
}
