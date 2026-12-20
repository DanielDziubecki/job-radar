using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Evals;

/// <summary>
/// The <c>eval extraction --dataset &lt;dir&gt; --out &lt;file&gt; [--prompt &lt;file&gt;] [--model &lt;slug&gt;]</c> command:
/// sends every JSONL case in the dataset directory through the keyed extraction client with the pinned model (or a
/// validated override) and the exact <see cref="ExtractionJob"/> call shape, and writes aggregate metrics JSON.
/// The thresholds are code constants, both inclusive: salary-exact ≥ 95% and required-skills F1 ≥ 0.9 set the exit
/// code (0 met, 1 below, 2 refused, 3 operational failure). Stdout holds only counts, the model slug and the status
/// line; no case content is printed or logged.
/// </summary>
internal static partial class EvalExtractionCommand
{
    public const string Name = "eval";

    public const int Succeeded = 0;

    public const int BelowThreshold = 1;

    public const int Refused = 2;

    public const int OperationalFailure = 3;

    /// <summary>The plan's quality bar: salary fields exactly correct on at least 95% of cases.</summary>
    public const decimal SalaryExactPercentThreshold = 95m;

    /// <summary>The plan's quality bar: mean required-skills F1 at least 0.9.</summary>
    public const double RequiredSkillsF1Threshold = 0.9;

    private const string LoggerCategory = "JobRadar.Worker.Evals." + nameof(EvalExtractionCommand);

    private const string Subcommand = "extraction";

    private static readonly JsonSerializerOptions MetricsJson = new() { WriteIndented = true };

    /// <summary>The parsed invocation; an invalid one carries its refusal code and nothing else is read.</summary>
    internal sealed record Arguments(
        bool Valid,
        string RefusalReason,
        string OutFile,
        string Model,
        int MaxAttempts,
        string? PromptContent,
        IReadOnlyList<EvalCase> Cases);

    /// <summary>One dataset case: the raw payload and the hand-checked fields.</summary>
    internal sealed record EvalCase(string Id, string Payload, IReadOnlyList<ExpectedSalaryRange> SalaryRanges, IReadOnlyList<string> RequiredSkills);

    /// <summary>One hand-checked salary range; the period is the parser's lowercase word.</summary>
    internal sealed record ExpectedSalaryRange(string ContractType, decimal Min, decimal? Max, string Currency, string Period);

    /// <summary>
    /// Parses and validates the whole invocation before any host is built: the arguments, the model slug, the prompt
    /// file, the dataset and the tracked eval config. Any refusal exits 2 without a client call or an out file.
    /// </summary>
    public static Arguments Parse(string[] args)
    {
        string? dataset = null, outFile = null, prompt = null, model = null;
        var valid = args.Length > 0 && args[0] == Subcommand;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dataset":
                    valid &= dataset is null && i + 1 < args.Length;
                    dataset = i + 1 < args.Length ? args[++i] : string.Empty;
                    break;
                case "--out":
                    valid &= outFile is null && i + 1 < args.Length;
                    outFile = i + 1 < args.Length ? args[++i] : string.Empty;
                    break;
                case "--prompt":
                    valid &= prompt is null && i + 1 < args.Length;
                    prompt = i + 1 < args.Length ? args[++i] : string.Empty;
                    break;
                case "--model":
                    valid &= model is null && i + 1 < args.Length;
                    model = i + 1 < args.Length ? args[++i] : string.Empty;
                    break;
                default:
                    // Unknown, repeated and Key=Value arguments (including --Llm:*) are never read as host configuration.
                    valid = false;
                    break;
            }
        }

        valid &= dataset is not null && outFile is not null;
        if (!valid || dataset is null || outFile is null)
        {
            return Invalid("bad_arguments");
        }

        if (model is not null && !ModelSlug.IsValid(model, allowPreset: true))
        {
            return Invalid("invalid_model");
        }

        if (prompt is not null && !File.Exists(prompt))
        {
            return Invalid("prompt_missing");
        }

        if (!Directory.Exists(dataset))
        {
            return Invalid("dataset_missing");
        }

        var files = Directory.GetFiles(dataset, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            return Invalid("dataset_empty");
        }

        var cases = new List<EvalCase>();
        foreach (var file in files)
        {
            foreach (var line in File.ReadLines(file))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (!TryReadCase(line, out var evalCase))
                {
                    return Invalid("dataset_invalid");
                }

                cases.Add(evalCase);
            }
        }

        if (cases.Count == 0)
        {
            return Invalid("dataset_empty");
        }

        EvalConfig config;
        try
        {
            config = EvalConfig.Load();
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            return Invalid("config_invalid");
        }

        return new Arguments(
            true,
            string.Empty,
            outFile,
            model ?? config.Models.Extraction,
            config.Pipeline.ExtractionMaxAttempts,
            prompt is null ? null : File.ReadAllText(prompt),
            cases);
    }

    /// <summary>Runs every case, writes the metrics file and the content-free report, and returns the exit code.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, Arguments arguments, TextWriter stdout, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        try
        {
            var client = services.GetRequiredKeyedService<IChatClient>(LlmSteps.Extraction);
            var systemPrompt = arguments.PromptContent ?? ExtractionJob.SystemPrompt;
            var chatOptions = new ChatOptions { ResponseFormat = ExtractedOfferParser.ResponseFormat, ModelId = arguments.Model };
            var exact = 0;
            var failures = 0;
            var f1Sum = 0d;
            var cost = 0m;
            var callsWithoutCost = 0;
            var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var evalCase in arguments.Cases)
            {
                var messages = ExtractionJob.Messages(evalCase.Payload, systemPrompt);
                ExtractedOffer? extracted = null;
                string? failureReason = null;
                var attempts = 0;
                while (attempts < arguments.MaxAttempts)
                {
                    attempts++;
                    ChatResponse response;
                    try
                    {
                        response = await client.GetResponseAsync(messages, chatOptions, cancellationToken).ConfigureAwait(false);
                    }
                    catch (LlmRequestFailedException)
                    {
                        failureReason = "request_failed";
                        break;
                    }
                    catch (LlmInputTooLargeException)
                    {
                        failureReason = LlmInputTooLargeException.ReasonCode;
                        break;
                    }

                    if (ReportedCost(response) is { } callCost)
                    {
                        cost += callCost;
                    }
                    else
                    {
                        callsWithoutCost++;
                    }

                    var result = ExtractedOfferParser.Parse(response.Text, evalCase.Payload);
                    if (result.Offer is { } offer)
                    {
                        extracted = offer;
                        break;
                    }

                    failureReason = result.FailureReason ?? "invalid";
                }

                if (extracted is null)
                {
                    failures++;
                    var reason = failureReason ?? "invalid";
                    reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                    continue;
                }

                if (SalaryExact(extracted.SalaryRanges, evalCase.SalaryRanges))
                {
                    exact++;
                }

                f1Sum += SkillsF1(extracted.RequiredSkills, evalCase.RequiredSkills);
            }

            var total = arguments.Cases.Count;
            // The gate reads the unrounded scores; rounding is for display only, so a score just below a cutoff
            // can never round up into a pass.
            var salaryExactPercentRaw = exact * 100m / total;
            var requiredSkillsF1Raw = f1Sum / total;
            var passed = salaryExactPercentRaw >= SalaryExactPercentThreshold && requiredSkillsF1Raw >= RequiredSkillsF1Threshold;
            var salaryExactPercent = Math.Round(salaryExactPercentRaw, 2);
            var requiredSkillsF1 = Math.Round(requiredSkillsF1Raw, 4);
            var failureReasons = new JsonObject();
            foreach (var (reason, count) in reasons.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                failureReasons[reason] = count;
            }

            var metrics = new JsonObject
            {
                ["cases"] = total,
                ["salaryExactPercent"] = salaryExactPercent,
                ["requiredSkillsF1"] = requiredSkillsF1,
                ["failures"] = failures,
                ["failureReasons"] = failureReasons,
                ["costUsd"] = cost,
                ["callsWithoutReportedCost"] = callsWithoutCost,
                ["model"] = arguments.Model,
                ["thresholds"] = new JsonObject
                {
                    ["salaryExactPercent"] = SalaryExactPercentThreshold,
                    ["requiredSkillsF1"] = RequiredSkillsF1Threshold,
                },
                ["passed"] = passed,
            };
            await File.WriteAllTextAsync(arguments.OutFile, metrics.ToJsonString(MetricsJson), cancellationToken)
                .ConfigureAwait(false);

            LogSummary(logger, total, exact, failures, cost, callsWithoutCost);
            var report = new List<string>
            {
                string.Create(CultureInfo.InvariantCulture, $"cases={total}"),
                string.Create(CultureInfo.InvariantCulture, $"salary_exact_percent={salaryExactPercent}"),
                string.Create(CultureInfo.InvariantCulture, $"required_skills_f1={requiredSkillsF1}"),
                string.Create(CultureInfo.InvariantCulture, $"failures={failures}"),
                string.Create(CultureInfo.InvariantCulture, $"cost_usd={cost}"),
                string.Create(CultureInfo.InvariantCulture, $"calls_without_reported_cost={callsWithoutCost}"),
                "model=" + arguments.Model,
                "status=" + (passed ? "passed" : "below_threshold"),
            };
            foreach (var line in report)
            {
                await stdout.WriteLineAsync(line).ConfigureAwait(false);
            }

            return passed ? Succeeded : BelowThreshold;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Operational failure (LlmNotConfiguredException included): only the exception type is logged.
            LogFailed(logger, exception.GetType().Name);
            await stdout.WriteLineAsync("status=failed").ConfigureAwait(false);
            return OperationalFailure;
        }
    }

    private static Arguments Invalid(string reason) => new(false, reason, string.Empty, string.Empty, 0, null, []);

    /// <summary>Reads one JSONL case; any malformed shape is a refusal, never a thrown parse error with case text.</summary>
    private static bool TryReadCase(string line, out EvalCase evalCase)
    {
        evalCase = new EvalCase(string.Empty, string.Empty, [], []);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            try
            {
                return TryReadFields(document.RootElement, out evalCase);
            }
            catch (InvalidOperationException)
            {
                // Valid JSON can still escape an unpaired surrogate (\ud800) in a member name or a string value;
                // decoding it throws, and that is an invalid dataset line, never a thrown error with case text.
                return false;
            }
        }
    }

    private static bool TryReadFields(JsonElement root, out EvalCase evalCase)
    {
        evalCase = new EvalCase(string.Empty, string.Empty, [], []);
        if (root.ValueKind != JsonValueKind.Object
                || !NonBlankString(root, "id", out var id)
                || !NonBlankString(root, "payload", out var payload)
                || !root.TryGetProperty("expected", out var expected) || expected.ValueKind != JsonValueKind.Object
                || !expected.TryGetProperty("salaryRanges", out var ranges) || ranges.ValueKind != JsonValueKind.Array
                || !expected.TryGetProperty("requiredSkills", out var skills) || skills.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var expectedRanges = new List<ExpectedSalaryRange>();
        foreach (var item in ranges.EnumerateArray())
        {
            if (!TryReadRange(item, out var range))
            {
                return false;
            }

            expectedRanges.Add(range);
        }

        var expectedSkills = new List<string>();
        foreach (var item in skills.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                return false;
            }

            expectedSkills.Add(item.GetString() ?? string.Empty);
        }

        evalCase = new EvalCase(id, payload, expectedRanges, expectedSkills);
        return true;
    }

    private static bool TryReadRange(JsonElement item, out ExpectedSalaryRange range)
    {
        range = new ExpectedSalaryRange(string.Empty, 0m, null, string.Empty, string.Empty);
        if (item.ValueKind != JsonValueKind.Object
            || !NonBlankString(item, "contractType", out var contractType)
            || !NonBlankString(item, "currency", out var currency)
            || !NonBlankString(item, "period", out var period)
            || period is not ("hour" or "day" or "month" or "year")
            || !item.TryGetProperty("min", out var minElement) || minElement.ValueKind != JsonValueKind.Number
            || !minElement.TryGetDecimal(out var min) || min < 0)
        {
            return false;
        }

        decimal? max = null;
        if (item.TryGetProperty("max", out var maxElement) && maxElement.ValueKind != JsonValueKind.Null)
        {
            if (maxElement.ValueKind != JsonValueKind.Number || !maxElement.TryGetDecimal(out var maxValue) || maxValue < min)
            {
                return false;
            }

            max = maxValue;
        }

        range = new ExpectedSalaryRange(contractType, min, max, currency, period);
        return true;
    }

    private static bool NonBlankString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = property.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    /// <summary>
    /// Order-free multiset equality of the trimmed (contractType, min, max, currency, period) tuples; two empty lists
    /// are exact. The key is typed, so numerically equal amounts (100 and 100.00) match regardless of decimal scale.
    /// </summary>
    private static bool SalaryExact(IReadOnlyList<ExtractedSalaryRange> extracted, IReadOnlyList<ExpectedSalaryRange> expected)
    {
        if (extracted.Count != expected.Count)
        {
            return false;
        }

        var counts = new Dictionary<(string ContractType, decimal Min, decimal? Max, string Currency, string Period), int>();
        foreach (var range in extracted)
        {
            var key = (range.ContractType.Trim(), range.Min, range.Max, range.Currency, range.Period.ToString().ToLowerInvariant());
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        foreach (var range in expected)
        {
            var key = (range.ContractType.Trim(), range.Min, range.Max, range.Currency, range.Period);
            if (!counts.TryGetValue(key, out var count) || count == 0)
            {
                return false;
            }

            counts[key] = count - 1;
        }

        return true;
    }

    /// <summary>F1 over trimmed, ordinal-ignore-case sets; both empty scores 1, one empty scores 0.</summary>
    private static double SkillsF1(IReadOnlyList<string> extracted, IReadOnlyList<string> expected)
    {
        var extractedSet = extracted.Select(skill => skill.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectedSet = expected.Select(skill => skill.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (extractedSet.Count == 0 && expectedSet.Count == 0)
        {
            return 1d;
        }

        var shared = extractedSet.Count(expectedSet.Contains);
        return 2d * shared / (extractedSet.Count + expectedSet.Count);
    }

    /// <summary>The cost OpenRouter reported on a response, read the way <see cref="ExtractionJob"/> reads it.</summary>
    private static decimal? ReportedCost(ChatResponse response)
    {
        if (response.AdditionalProperties is null || !response.AdditionalProperties.TryGetValue(LlmUsage.CostKey, out var value))
        {
            return null;
        }

        return value switch
        {
            double d when double.IsFinite(d) && Math.Abs(d) < 1e15 => (decimal)d,
            decimal m => m,
            _ => null,
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval extraction: {Cases} cases, {Exact} salary-exact, {Failures} failed; cost {CostUsd} USD, {CallsWithoutReportedCost} calls without reported cost")]
    private static partial void LogSummary(ILogger logger, int cases, int exact, int failures, decimal costUsd, int callsWithoutReportedCost);

    [LoggerMessage(Level = LogLevel.Error, Message = "Eval extraction failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
