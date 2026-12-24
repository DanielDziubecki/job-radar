using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Evals;

/// <summary>
/// The hand-run <c>eval criteria-judge --dataset &lt;dir&gt;</c> command (#247): for every JSONL case it reads the
/// filter sentence with <see cref="SourceFilterParser"/>, judges the offer payload with <see cref="ICriteriaJudge"/>
/// against the non-salary criteria, checks a salary floor in code (<see cref="SourceCriteriaDecision.CompareFloor"/>) against the
/// case's expected extraction, and applies <see cref="CriteriaDropRule"/> at <c>Criteria:DropProbability</c> and at
/// each sweep threshold of the tracked eval config. Stdout holds only counts, rates, thresholds and the status line;
/// exit 0 passed, 1 a false drop or accuracy below the gate, 2 refused, 3 operational failure.
/// </summary>
internal static partial class EvalCriteriaJudgeCommand
{
    public const string Subcommand = "criteria-judge";

    private const string LoggerCategory = "JobRadar.Worker.Evals." + nameof(EvalCriteriaJudgeCommand);

    // The boards a dataset line may name: the legacy kinds the dataset was written for, now without search fields (#366).
    private static readonly string[] Boards = [OfferSource.JustJoinItKind, OfferSource.NoFluffJobsKind];

    /// <summary>The parsed invocation; an invalid one carries its refusal code and nothing else is read.</summary>
    internal sealed record Arguments(bool Valid, string RefusalReason, EvalCriteriaJudge Gate, IReadOnlyList<JudgeCase> Cases);

    /// <summary>
    /// One dataset case: the filter, the offer payload, the expected verdict per criterion, the expected salary ranges
    /// and the owner's language the parser describes the criteria in (#306; Polish when the line has no <c>language</c>).
    /// </summary>
    internal sealed record JudgeCase(string Id, string Board, string Filter, string Payload, IReadOnlyList<ExpectedCriterion> Expected, IReadOnlyList<SalaryRange> SalaryRanges, AppLanguage Language);

    /// <summary>One expected criterion: its kind and the expected answer.</summary>
    internal sealed record ExpectedCriterion(SourceCriterionKind Kind, CriterionAnswer Verdict);

    /// <summary>
    /// Parses and validates the whole invocation before any host is built: the arguments, the dataset and the tracked
    /// eval config (or <paramref name="configPath"/> in tests). Any refusal exits 2 without a model call.
    /// </summary>
    public static Arguments Parse(string[] args, string? configPath)
    {
        string? dataset = null;
        var valid = args.Length > 0 && args[0] == Subcommand;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--dataset")
            {
                EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref dataset);
            }
            else
            {
                // Unknown, repeated and Key=Value arguments are never read as host configuration.
                valid = false;
            }
        }

        if (!valid || string.IsNullOrWhiteSpace(dataset))
        {
            return Invalid("bad_arguments");
        }

        var refusal = EvalDataset.ReadLines(dataset, out var lines);
        if (refusal is not null)
        {
            return Invalid(refusal);
        }

        var cases = new List<JudgeCase>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (TryReadCase(line) is not { } judgeCase || !ids.Add(judgeCase.Id))
            {
                return Invalid("dataset_invalid");
            }

            cases.Add(judgeCase);
        }

        EvalConfig config;
        try
        {
            config = configPath is null ? EvalConfig.Load() : EvalConfig.Load(configPath);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return Invalid("config_invalid");
        }

        return new Arguments(true, string.Empty, config.CriteriaJudge, cases);
    }

    /// <summary>Runs every case and writes the content-free report; returns the exit code.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, Arguments arguments, TextWriter stdout, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        if (DropProbability(services.GetRequiredService<IConfiguration>()) is not { } dropProbability)
        {
            await stdout.WriteLineAsync("refused=config_invalid").ConfigureAwait(false);
            return EvalExtractionCommand.Refused;
        }

        try
        {
            var parser = services.GetRequiredService<SourceFilterParser>();
            var judge = services.GetRequiredService<ICriteriaJudge>();
            var thresholds = arguments.Gate.SweepDropProbabilities.Append(dropProbability).Distinct().ToList();
            var tally = new Tally(thresholds);
            foreach (var judgeCase in arguments.Cases)
            {
                await RunCaseAsync(parser, judge, judgeCase, tally, cancellationToken).ConfigureAwait(false);
            }

            var accuracy = tally.Expected == 0 ? 0d : (double)tally.Correct / tally.Expected;
            var unclearRate = tally.Judged == 0 ? 0d : (double)tally.Unclear / tally.Judged;
            var falseDrops = tally.FalseDrops[dropProbability];
            var passed = falseDrops == 0 && accuracy >= arguments.Gate.MinAccuracy;
            LogSummary(logger, arguments.Cases.Count, tally.Expected, tally.Correct, falseDrops, tally.ParseFailures, tally.JudgeFailures);

            var report = new List<string>
            {
                Line($"cases={arguments.Cases.Count}"),
                Line($"criteria={tally.Expected}"),
                Line($"correct={tally.Correct}"),
                Line($"accuracy={Math.Round(accuracy, 4)}"),
                Line($"min_accuracy={arguments.Gate.MinAccuracy}"),
                Line($"judged={tally.Judged}"),
                Line($"unclear_rate={Math.Round(unclearRate, 4)}"),
                Line($"drop_probability={dropProbability}"),
                Line($"false_drops={falseDrops}"),
            };
            report.AddRange(arguments.Gate.SweepDropProbabilities.Distinct().Select(p => Line($"false_drops_at_{p}={tally.FalseDrops[p]}")));
            report.Add(Line($"unmatched_expected={tally.UnmatchedExpected}"));
            report.Add(Line($"extra_criteria={tally.ExtraCriteria}"));
            report.Add(Line($"parse_failures={tally.ParseFailures}"));
            report.AddRange(tally.ParseFailureReasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => Line($"parse_failure_{p.Key}={p.Value}")));
            report.Add(Line($"judge_failures={tally.JudgeFailures}"));
            report.AddRange(tally.JudgeFailureReasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => Line($"judge_failure_{p.Key}={p.Value}")));
            report.Add("status=" + (passed ? "passed" : "below_threshold"));
            foreach (var line in report)
            {
                await stdout.WriteLineAsync(line).ConfigureAwait(false);
            }

            return passed ? EvalExtractionCommand.Succeeded : EvalExtractionCommand.BelowThreshold;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Operational failure: only the exception type is logged.
            LogFailed(logger, exception.GetType().Name);
            await stdout.WriteLineAsync("status=failed").ConfigureAwait(false);
            return EvalExtractionCommand.OperationalFailure;
        }
    }

    private static async Task RunCaseAsync(SourceFilterParser parser, ICriteriaJudge judge, JudgeCase judgeCase, Tally tally, CancellationToken cancellationToken)
    {
        tally.Expected += judgeCase.Expected.Count;
        var parsed = await parser.ParseAsync(judgeCase.Filter, judgeCase.Board, judgeCase.Language, cancellationToken).ConfigureAwait(false);
        if (parsed.Criteria is not { } criteria)
        {
            tally.ParseFailures++;
            var reason = parsed.FailureReason ?? SourceFilterFailures.AnswerInvalid;
            tally.ParseFailureReasons[reason] = tally.ParseFailureReasons.GetValueOrDefault(reason) + 1;
            return;
        }

        // Expected entries pair with parsed criteria by kind, in order within each kind.
        var expectedFor = new Dictionary<string, CriterionAnswer>(StringComparer.Ordinal);
        var unmatched = 0;
        foreach (var group in judgeCase.Expected.GroupBy(e => e.Kind))
        {
            var partners = criteria.Criteria.Where(c => c.Kind == group.Key).ToList();
            var index = 0;
            foreach (var expected in group)
            {
                if (index < partners.Count)
                {
                    expectedFor[partners[index++].Id] = expected.Verdict;
                }
                else
                {
                    unmatched++;
                }
            }
        }

        tally.UnmatchedExpected += unmatched;
        tally.ExtraCriteria += criteria.Criteria.Count(c => !expectedFor.ContainsKey(c.Id));

        // A salary floor is never sent to the judge: code compares it with the expected extraction.
        var judged = new SourceCriteria(criteria.Criteria.Where(c => c.Kind != SourceCriterionKind.SalaryFloor));
        IReadOnlyList<CriterionVerdict> verdicts = [];
        if (judged.Criteria.Count > 0)
        {
            var judgment = await judge.JudgeAsync(judgeCase.Payload, judged, cancellationToken).ConfigureAwait(false);
            if (judgment.Failure is { } failure)
            {
                // As in production the offer is kept (not checked); every expected criterion of the case is incorrect.
                tally.JudgeFailures++;
                var reason = JsonNamingPolicy.SnakeCaseLower.ConvertName(failure.ToString());
                tally.JudgeFailureReasons[reason] = tally.JudgeFailureReasons.GetValueOrDefault(reason) + 1;
                return;
            }

            verdicts = judgment.Verdicts;
        }

        foreach (var (floor, salary) in criteria.Criteria.Select(c => (c, c.Salary)))
        {
            if (salary is null)
            {
                continue;
            }

            var check = SourceCriteriaDecision.CompareFloor(judgeCase.SalaryRanges, salary);
            var answer = check switch
            {
                SalaryFloorCheck.Meets => CriterionAnswer.Meets,
                SalaryFloorCheck.Fails => CriterionAnswer.Fails,
                _ => CriterionAnswer.Unclear,
            };
            if (expectedFor.TryGetValue(floor.Id, out var expected) && expected == answer)
            {
                tally.Correct++;
            }
        }

        foreach (var verdict in verdicts)
        {
            tally.Judged++;
            if (verdict.Answer == CriterionAnswer.Unclear)
            {
                tally.Unclear++;
            }

            if (verdict.Status == CriterionVerdictStatus.Answered
                && expectedFor.TryGetValue(verdict.CriterionId, out var expected) && expected == verdict.Answer)
            {
                tally.Correct++;
            }
        }

        foreach (var threshold in tally.FalseDrops.Keys.ToList())
        {
            // A false drop: the production rule drops the offer on a criterion where meets or unclear was expected
            // (or that had no expected partner at all).
            var dropping = CriteriaDropRule.DroppingCriteria(verdicts, threshold);
            if (dropping.Any(id => !expectedFor.TryGetValue(id, out var expected) || expected != CriterionAnswer.Fails))
            {
                tally.FalseDrops[threshold]++;
            }
        }
    }

    /// <summary>
    /// <c>Criteria:DropProbability</c> from the host configuration, bound and validated as production does
    /// (<see cref="CriteriaOptions"/>, <see cref="CriteriaOptionsValidator"/>): its default when unset, null when invalid.
    /// </summary>
    private static double? DropProbability(IConfiguration configuration)
    {
        var options = new CriteriaOptions();
        var raw = configuration[CriteriaOptions.DropProbabilitySetting];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            options.DropProbability = value;
        }

        return new CriteriaOptionsValidator().Validate(null, options).Succeeded ? options.DropProbability : null;
    }

    private static string Line(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static Arguments Invalid(string reason) =>
        new(false, reason, new EvalCriteriaJudge(EvalConfig.DefaultCriteriaJudgeMinAccuracy, []), []);

    /// <summary>Reads one JSONL case; any malformed shape is null, never a thrown parse error with case text.</summary>
    private static JudgeCase? TryReadCase(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return ReadCase(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            // Includes an escaped unpaired surrogate, which throws on decoding.
            return null;
        }
    }

    private static JudgeCase? ReadCase(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !EvalExtractionCommand.NonBlankString(root, "id", out var id)
            || !EvalExtractionCommand.NonBlankString(root, "board", out var board)
            || !Boards.Contains(board, StringComparer.Ordinal)
            || !EvalExtractionCommand.NonBlankString(root, "filter", out var filter)
            || !EvalExtractionCommand.NonBlankString(root, "payload", out var payload)
            || !root.TryGetProperty("expected", out var expectedElement) || expectedElement.ValueKind != JsonValueKind.Array
            || expectedElement.GetArrayLength() == 0)
        {
            return null;
        }

        var expected = new List<ExpectedCriterion>();
        foreach (var item in expectedElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !EvalExtractionCommand.NonBlankString(item, "kind", out var kindName)
                || !Enum.TryParse<SourceCriterionKind>(kindName, ignoreCase: false, out var kind)
                || !Enum.IsDefined(kind) || !kindName.All(char.IsAsciiLetter)
                || !EvalExtractionCommand.NonBlankString(item, "verdict", out var verdictName))
            {
                return null;
            }

            CriterionAnswer? verdict = verdictName switch
            {
                "meets" => CriterionAnswer.Meets,
                "fails" => CriterionAnswer.Fails,
                "unclear" => CriterionAnswer.Unclear,
                _ => null,
            };
            if (verdict is null)
            {
                return null;
            }

            expected.Add(new ExpectedCriterion(kind, verdict.Value));
        }

        var ranges = new List<SalaryRange>();
        var hasRanges = root.TryGetProperty("extraction", out var extraction) && extraction.ValueKind == JsonValueKind.Object
            && extraction.TryGetProperty("salaryRanges", out var rangesElement) && rangesElement.ValueKind == JsonValueKind.Array;
        if (hasRanges)
        {
            foreach (var item in extraction.GetProperty("salaryRanges").EnumerateArray())
            {
                if (ReadRange(item) is not { } range)
                {
                    return null;
                }

                ranges.Add(range);
            }
        }

        if (expected.Any(e => e.Kind == SourceCriterionKind.SalaryFloor) && !hasRanges)
        {
            return null;
        }

        if (ReadLanguage(root) is not { } language)
        {
            return null;
        }

        return new JudgeCase(id, board, filter, payload, expected, ranges, language);
    }

    /// <summary>The optional <c>language</c>: missing is Polish, <c>"pl"</c> or <c>"en"</c> exactly; anything else is null.</summary>
    private static AppLanguage? ReadLanguage(JsonElement root)
    {
        if (!root.TryGetProperty("language", out var element))
        {
            return AppLanguage.Pl;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var code = element.GetString();
        return code is "pl" or "en" ? AppSettingsStore.FromCode(code) : null;
    }

    /// <summary>One expected salary range in the extraction set's shape; the period is a lowercase word.</summary>
    private static SalaryRange? ReadRange(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !EvalExtractionCommand.NonBlankString(item, "contractType", out var contractType)
            || !EvalExtractionCommand.NonBlankString(item, "currency", out var currency) || currency.Length != 3
            || !EvalExtractionCommand.NonBlankString(item, "period", out var periodName)
            || !item.TryGetProperty("min", out var minElement) || minElement.ValueKind != JsonValueKind.Number
            || !minElement.TryGetDecimal(out var min) || min < 0)
        {
            return null;
        }

        SalaryPeriod? period = periodName switch
        {
            "hour" => SalaryPeriod.Hour,
            "day" => SalaryPeriod.Day,
            "month" => SalaryPeriod.Month,
            "year" => SalaryPeriod.Year,
            _ => null,
        };
        if (period is null)
        {
            return null;
        }

        decimal? max = null;
        if (item.TryGetProperty("max", out var maxElement) && maxElement.ValueKind != JsonValueKind.Null)
        {
            if (maxElement.ValueKind != JsonValueKind.Number || !maxElement.TryGetDecimal(out var maxValue) || maxValue < min)
            {
                return null;
            }

            max = maxValue;
        }

        return new SalaryRange(contractType, min, max, currency, period.Value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval criteria-judge: {Cases} cases, {Criteria} criteria, {Correct} correct, {FalseDrops} false drops, {ParseFailures} parse failures, {JudgeFailures} judge failures")]
    private static partial void LogSummary(ILogger logger, int cases, int criteria, int correct, int falseDrops, int parseFailures, int judgeFailures);

    [LoggerMessage(Level = LogLevel.Error, Message = "Eval criteria-judge failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);

    /// <summary>The run's counters.</summary>
    private sealed class Tally(IEnumerable<double> thresholds)
    {
        public int Expected { get; set; }

        public int Correct { get; set; }

        public int Judged { get; set; }

        public int Unclear { get; set; }

        public int UnmatchedExpected { get; set; }

        public int ExtraCriteria { get; set; }

        public int ParseFailures { get; set; }

        public int JudgeFailures { get; set; }

        public Dictionary<string, int> ParseFailureReasons { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> JudgeFailureReasons { get; } = new(StringComparer.Ordinal);

        public Dictionary<double, int> FalseDrops { get; } = thresholds.ToDictionary(t => t, _ => 0);
    }
}
