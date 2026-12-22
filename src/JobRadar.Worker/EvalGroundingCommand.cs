using System.Diagnostics;
using System.Globalization;
using JobRadar.Core.Grounding;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker;

/// <summary>
/// The <c>eval-grounding</c> command (#142): loads the cases at <c>GroundingEval:CasesPath</c> (a checkout of the
/// private job-radar-evals repo, never this repo), runs the application helper and the relevance judge on each
/// (<see cref="GroundingEval"/>), prints one line per case and an overall line, and sends the overall measures to
/// Langfuse as scores on the run's <c>grounding-eval</c> trace. Exits 0 when the run passes, 2 when a bar is missed
/// (the share after removal below 1 always misses), and 1 when it cannot run (one reason code or exception type
/// logged). Stdout holds only case ids, counts, measures and exception types.
/// </summary>
internal static partial class EvalGroundingCommand
{
    public const string Name = "eval-grounding";

    public const int Passed = 0;

    public const int Failed = 1;

    public const int BelowThreshold = 2;

    private const string LoggerCategory = "JobRadar.Worker." + nameof(EvalGroundingCommand);

    public static async Task<int> RunAsync(IServiceProvider services, TextWriter stdout, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        try
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            var options = configuration.GetSection(GroundingEvalOptions.SectionName).Get<GroundingEvalOptions>() ?? new GroundingEvalOptions();
            if (string.IsNullOrWhiteSpace(options.CasesPath))
            {
                LogCannotRun(logger, "cases_path_not_configured");
                return Failed;
            }

            if (!File.Exists(options.CasesPath))
            {
                LogCannotRun(logger, "cases_file_not_found");
                return Failed;
            }

            IReadOnlyList<GroundingEvalCase> cases;
            try
            {
                cases = GroundingEvalCases.Load(options.CasesPath);
            }
            catch (GroundingEvalCasesException exception)
            {
                LogCannotRun(logger, exception.Reason);
                return Failed;
            }

            var eval = services.GetRequiredService<GroundingEval>();
            using var activity = JobRadarActivitySources.ActivitySource.StartActivity(GroundingEval.SpanName, ActivityKind.Internal, parentContext: default);
            var results = new List<GroundingEvalCaseResult>();
            foreach (var evalCase in cases)
            {
                try
                {
                    results.Add(await eval.RunCaseAsync(evalCase, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The run goes on: this case counts no claims and its line records the exception type only.
                    var error = exception.GetType().Name;
                    LogCaseFailed(logger, evalCase.Id, error);
                    results.Add(GroundingEvalCaseResult.Failed(evalCase.Id, error));
                }
            }

            var overall = GroundingEvalTotals.Overall(results);
            var passed = overall.Passes(options.Thresholds);
            foreach (var result in results)
            {
                var line = "case id=" + result.Id + " " + Measures(GroundingEvalTotals.Of(result));
                await stdout.WriteLineAsync(result.Error is null ? line : line + " error=" + result.Error).ConfigureAwait(false);
            }

            await stdout.WriteLineAsync("overall " + Measures(overall) + " passed=" + (passed ? "true" : "false")).ConfigureAwait(false);

            activity?.SetTag("jobradar.grounding_eval.cases", results.Count);
            activity?.SetTag("jobradar.grounding_eval.claims", overall.Claims);
            activity?.SetTag("jobradar.grounding_eval.kept", overall.Kept);
            activity?.SetTag("jobradar.grounding_eval.judge_failed", overall.JudgeFailed);
            activity?.SetTag("jobradar.grounding_eval.passed", passed);
            var traceId = activity?.TraceId.ToString() ?? ActivityTraceId.CreateRandom().ToString();
            await services.GetRequiredService<GroundingEvalScoreSender>().SendAsync(traceId, overall, cancellationToken).ConfigureAwait(false);

            LogFinished(logger, results.Count, passed);
            return passed ? Passed : BelowThreshold;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogCannotRun(logger, exception.GetType().Name);
            return Failed;
        }
    }

    private static string Measures(GroundingEvalTotals totals) =>
        string.Create(CultureInfo.InvariantCulture, $"claims={totals.Claims} kept={totals.Kept}")
        + " traceable_before=" + Format(totals.TraceableBefore)
        + " traceable_after=" + Format(totals.TraceableAfter)
        + " relevance_mean=" + Format(totals.RelevanceMean)
        + " judge_failed=" + totals.JudgeFailed.ToString(CultureInfo.InvariantCulture);

    private static string Format(double? value) =>
        value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "null";

    [LoggerMessage(Level = LogLevel.Error, Message = "Grounding eval cannot run ({Reason})")]
    private static partial void LogCannotRun(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Grounding eval case {Id} failed ({ExceptionType})")]
    private static partial void LogCaseFailed(ILogger logger, string id, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Grounding eval finished: {Cases} case(s), passed={Passed}")]
    private static partial void LogFinished(ILogger logger, int cases, bool passed);
}
