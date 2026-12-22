using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Market;
using JobRadar.Worker.MarketEval;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker;

/// <summary>
/// The <c>eval-market</c> command (#131): loads the question set at <c>MarketEval:SetPath</c> (a checkout of the
/// private job-radar-evals repo, never this repo), asks each question through <c>IMarketQuestionService</c>, scores
/// the answers (docs/MARKET_EVAL.md), prints the scores and writes the JSON report to <c>MarketEval:ReportPath</c>.
/// The report destination must be a new file: an existing one is refused before any question is asked, and the
/// write itself never replaces a file, so the private question set and answer key can never be overwritten.
/// Exits 0 when every threshold is met, 2 when one is missed, and 1 when the run cannot go ahead (one reason code
/// or exception type logged). Stdout and the report hold only ids, kinds, scores, counts and exception types.
/// </summary>
internal static partial class EvalMarketCommand
{
    public const string Name = "eval-market";

    public const int Passed = 0;

    public const int Failed = 1;

    public const int BelowThreshold = 2;

    private const string LoggerCategory = "JobRadar.Worker." + nameof(EvalMarketCommand);

    private static readonly JsonSerializerOptions ReportJson = new() { WriteIndented = true };

    public static async Task<int> RunAsync(IServiceProvider services, TextWriter stdout, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        try
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            var options = configuration.GetSection(MarketEvalOptions.SectionName).Get<MarketEvalOptions>() ?? new MarketEvalOptions();
            if (string.IsNullOrWhiteSpace(options.SetPath))
            {
                LogCannotRun(logger, "set_path_not_configured");
                return Failed;
            }

            if (!File.Exists(options.SetPath))
            {
                LogCannotRun(logger, "set_file_not_found");
                return Failed;
            }

            // The report must never overwrite any existing file — above all the private question set and answer key,
            // reached through the same path, a symbolic link or a hard link (review of #131). Refuse an occupied
            // destination before any question is asked; the CreateNew write below enforces it again at the write
            // itself, so a destination that appears while scoring is refused too, on every platform.
            if (ReportDestinationExists(options.ReportPath))
            {
                LogCannotRun(logger, "report_path_exists");
                return Failed;
            }

            IReadOnlyList<MarketEvalQuestion> questions;
            try
            {
                questions = MarketEvalSet.Load(options.SetPath);
            }
            catch (MarketEvalSetException exception)
            {
                LogCannotRun(logger, exception.Reason);
                return Failed;
            }

            // One scope per run: the real workflow uses the scoped OfferDbContext.
            await using var scope = services.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IMarketQuestionService>() is not { } service)
            {
                LogCannotRun(logger, "service_not_registered");
                return Failed;
            }

            var results = new List<MarketEvalQuestionResult>();
            foreach (var question in questions)
            {
                MarketAnswer? answer = null;
                string? error = null;
                try
                {
                    answer = await service.AskAsync(question.Question, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The run goes on: this question scores 0 and the report records the exception type only.
                    error = exception.GetType().Name;
                    LogQuestionFailed(logger, question.Id, error);
                }

                results.Add(new MarketEvalQuestionResult(question.Id, question.Kind, MarketEvalScorer.ScoreQuestion(question, answer), error));
            }

            var overall = MarketEvalScorer.Overall(results);
            var passed = MarketEvalScorer.Passes(overall, options.Thresholds);
            foreach (var result in results)
            {
                await stdout.WriteLineAsync(QuestionLine(result)).ConfigureAwait(false);
            }

            await stdout.WriteLineAsync(OverallLine(overall, passed)).ConfigureAwait(false);
            FileStream report;
            try
            {
                // CreateNew fails when the destination exists — including a symbolic or hard link that appeared
                // after the pre-run check — so the write can never truncate an existing file.
                report = new FileStream(options.ReportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (ReportDestinationExists(options.ReportPath))
            {
                LogCannotRun(logger, "report_path_exists");
                return Failed;
            }

            await using (report)
            {
                await using var writer = new StreamWriter(report);
                await writer.WriteAsync(Report(results, overall, passed).ToJsonString(ReportJson)).ConfigureAwait(false);
            }

            LogFinished(logger, results.Count, passed);
            return passed ? Passed : BelowThreshold;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogCannotRun(logger, exception.GetType().Name);
            return Failed;
        }
    }

    /// <summary>True when anything already occupies the destination: a file or directory, or a symbolic link even
    /// to a target that does not exist yet. A hard link is an existing file, so this covers it on every platform.</summary>
    private static bool ReportDestinationExists(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            return true;
        }

        try
        {
            // A dangling symbolic link occupies the destination too; ResolveLinkTarget sees the link itself.
            return File.ResolveLinkTarget(path, returnFinalTarget: false) is not null;
        }
        catch (IOException)
        {
            // Nothing at all stands at the path (not even a link): the destination is free.
            return false;
        }
    }

    private static string QuestionLine(MarketEvalQuestionResult result)
    {
        var line = "question id=" + result.Id + " kind=" + MarketEvalSet.KindName(result.Kind);
        foreach (var (name, score) in NamedScores(result.Scores))
        {
            if (score is not null)
            {
                line += " " + name + "=" + Format(score);
            }
        }

        return result.Error is null ? line : line + " error=" + result.Error;
    }

    private static string OverallLine(MarketEvalScores overall, bool passed)
    {
        var line = "overall";
        foreach (var (name, score) in NamedScores(overall))
        {
            line += " " + name + "=" + Format(score);
        }

        return line + " passed=" + (passed ? "true" : "false");
    }

    private static IEnumerable<(string Name, double? Score)> NamedScores(MarketEvalScores scores)
    {
        yield return ("recall", scores.Recall);
        yield return ("precision", scores.Precision);
        yield return ("numeric_match", scores.NumericMatch);
        yield return ("not_enough_data_accuracy", scores.NotEnoughDataAccuracy);
        yield return ("citation_share", scores.CitationShare);
    }

    private static string Format(double? score) =>
        score?.ToString("0.####", CultureInfo.InvariantCulture) ?? "null";

    private static JsonObject Report(IReadOnlyList<MarketEvalQuestionResult> results, MarketEvalScores overall, bool passed)
    {
        var questions = new JsonArray();
        foreach (var result in results)
        {
            var scores = new JsonObject();
            foreach (var (name, score) in NamedScores(result.Scores))
            {
                if (score is not null)
                {
                    scores[name] = score;
                }
            }

            var question = new JsonObject
            {
                ["id"] = result.Id,
                ["kind"] = MarketEvalSet.KindName(result.Kind),
                ["scores"] = scores,
            };
            if (result.Error is not null)
            {
                question["error"] = result.Error;
            }

            questions.Add(question);
        }

        var overallObject = new JsonObject();
        foreach (var (name, score) in NamedScores(overall))
        {
            overallObject[name] = score is null ? null : JsonValue.Create(score.Value);
        }

        overallObject["passed"] = passed;
        return new JsonObject { ["questions"] = questions, ["overall"] = overallObject };
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Market eval cannot run ({Reason})")]
    private static partial void LogCannotRun(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Market eval question {Id} failed ({ExceptionType})")]
    private static partial void LogQuestionFailed(ILogger logger, string id, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Market eval finished: {Questions} question(s), passed={Passed}")]
    private static partial void LogFinished(ILogger logger, int questions, bool passed);
}
