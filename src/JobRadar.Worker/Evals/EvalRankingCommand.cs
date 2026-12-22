using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Llm;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Evals;

/// <summary>
/// The <c>eval ranking --dataset &lt;dir&gt; --profile &lt;file&gt; --out &lt;file&gt; [--baseline]
/// [--ranking-prompt &lt;file&gt;] [--screening-prompt &lt;file&gt;] [--ranking-model &lt;slug&gt;]
/// [--screening-model &lt;slug&gt;] [--embedding-model &lt;slug&gt;]</c> command. Gate mode runs the 👍/👎-labelled
/// cases in memory through the ranking pipeline's own pieces, in <see cref="RankingJob"/>'s order: the hard filter on
/// the profile's deal-breakers, the vector prefilter (top N nearest the profile embedding by cosine, ties by case id),
/// one screening call per kept offer (a reject is cut, anything else falls
/// through) and strong scoring with up to the pinned number of attempts. Prefilter N, the cascade, models and prompts
/// come from the tracked eval config, never appsettings; each override changes only its own stage. Baseline mode
/// scores every case with the strong prompt only and is informational. Writes metrics JSON; stdout holds only counts,
/// rates, model slugs, cost and the status line. Exit codes: 0 passed (or a completed baseline), 1 below the
/// threshold, 2 refused, 3 operational failure.
/// </summary>
internal static partial class EvalRankingCommand
{
    public const string Subcommand = "ranking";

    /// <summary>How many top-scored offers precision is measured on.</summary>
    public const int TopK = 5;

    private const string LoggerCategory = "JobRadar.Worker.Evals." + nameof(EvalRankingCommand);

    /// <summary>The parsed invocation; an invalid one carries its refusal code and nothing else is read.</summary>
    internal sealed record Arguments(
        bool Valid,
        string RefusalReason,
        string OutFile,
        bool Baseline,
        string ScreeningModel,
        string RankingModel,
        string EmbeddingModel,
        string ExtractionModel,
        string? ScreeningPrompt,
        string? RankingPrompt,
        int PrefilterTopN,
        int RankingMaxAttempts,
        decimal Threshold,
        ProfileSnapshot? Profile,
        IReadOnlyList<RankingCase> Cases);

    /// <summary>One labelled case: the typed offer, its raw payload and whether Daniel rated it 👍.</summary>
    internal sealed record RankingCase(string Id, bool ThumbsUp, Offer Offer, string Payload);

    /// <summary>
    /// Parses and validates the whole invocation before any host is built: the arguments, the model slugs, the prompt
    /// and profile files, the dataset and the tracked eval config (or <paramref name="configPath"/>). Any refusal exits
    /// 2 without a client call or an out file.
    /// </summary>
    public static Arguments Parse(string[] args, string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? dataset = null, profile = null, outFile = null, rankingPrompt = null, screeningPrompt = null;
        string? rankingModel = null, screeningModel = null, embeddingModel = null;
        var baseline = false;
        var valid = args.Length > 0 && args[0] == Subcommand;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dataset":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref dataset);
                    break;
                case "--profile":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref profile);
                    break;
                case "--out":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref outFile);
                    break;
                case "--ranking-prompt":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref rankingPrompt);
                    break;
                case "--screening-prompt":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref screeningPrompt);
                    break;
                case "--ranking-model":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref rankingModel);
                    break;
                case "--screening-model":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref screeningModel);
                    break;
                case "--embedding-model":
                    EvalExtractionCommand.TakeValue(args, ref i, ref valid, ref embeddingModel);
                    break;
                case "--baseline":
                    valid &= !baseline;
                    baseline = true;
                    break;
                default:
                    // Unknown, repeated and Key=Value arguments (including --Llm:*) are never read as host configuration.
                    valid = false;
                    break;
            }
        }

        valid &= !string.IsNullOrWhiteSpace(dataset) && !string.IsNullOrWhiteSpace(profile) && !string.IsNullOrWhiteSpace(outFile);
        if (!valid || dataset is null || profile is null || outFile is null)
        {
            return Invalid("bad_arguments");
        }

        foreach (var model in new[] { rankingModel, screeningModel, embeddingModel })
        {
            if (model is not null && !ModelSlug.IsValid(model, allowPreset: true))
            {
                return Invalid("invalid_model");
            }
        }

        if ((rankingPrompt is not null && !File.Exists(rankingPrompt)) || (screeningPrompt is not null && !File.Exists(screeningPrompt)))
        {
            return Invalid("prompt_missing");
        }

        if (!File.Exists(profile))
        {
            return Invalid("profile_missing");
        }

        var refusal = EvalDataset.ReadLines(dataset, out var lines);
        if (refusal is not null)
        {
            return Invalid(refusal);
        }

        var cases = new List<RankingCase>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (!TryReadCase(line, out var rankingCase) || !ids.Add(rankingCase.Id))
            {
                return Invalid("dataset_invalid");
            }

            cases.Add(rankingCase);
        }

        var profileBytes = File.ReadAllBytes(profile);
        ProfileSnapshot snapshot;
        try
        {
            ReadOnlySpan<byte> content = profileBytes;
            if (content.StartsWith(Encoding.UTF8.Preamble))
            {
                content = content[Encoding.UTF8.Preamble.Length..];
            }

            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
            snapshot = ProfileSnapshot.FromFile(ProfileParser.Parse(text), Convert.ToHexStringLower(SHA256.HashData(profileBytes)));
        }
        catch (Exception exception) when (exception is ProfileFormatException or DecoderFallbackException)
        {
            return Invalid("profile_invalid");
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

        return new Arguments(
            true,
            string.Empty,
            outFile,
            baseline,
            screeningModel ?? config.Models.Screening,
            rankingModel ?? config.Models.Ranking,
            embeddingModel ?? config.Models.Embeddings,
            config.Models.Extraction,
            screeningPrompt is null ? null : File.ReadAllText(screeningPrompt),
            rankingPrompt is null ? null : File.ReadAllText(rankingPrompt),
            config.Pipeline.PrefilterTopN,
            config.Pipeline.RankingMaxAttempts,
            config.Thresholds.RankingPrecisionAt5,
            snapshot,
            cases);
    }

    /// <summary>Runs gate or baseline mode, writes the metrics file and the content-free report, and returns the exit code.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, Arguments arguments, TextWriter stdout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(stdout);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        try
        {
            var profile = arguments.Profile ?? throw new InvalidOperationException("A valid invocation carries a profile.");
            var tally = new Tally();
            var toScore = arguments.Baseline
                ? arguments.Cases.ToList()
                : await GateCandidatesAsync(services, arguments, profile, tally, cancellationToken).ConfigureAwait(false);

            var rankingClient = services.GetRequiredKeyedService<IChatClient>(LlmSteps.Ranking);
            var rankingPrompt = arguments.RankingPrompt ?? RankingJob.SystemPrompt;
            var scores = new List<(RankingCase Case, int Score)>();
            foreach (var rankingCase in toScore)
            {
                if (await ScoreAsync(rankingClient, rankingPrompt, profile, rankingCase, arguments, tally, cancellationToken).ConfigureAwait(false) is { } score)
                {
                    scores.Add((rankingCase, score));
                }
                else
                {
                    tally.Failed++;
                }
            }

            var top = scores
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Case.Id, StringComparer.Ordinal)
                .Take(TopK)
                .ToList();
            var thumbsUpInTop = top.Count(s => s.Case.ThumbsUp);
            var precision = top.Count == 0 ? 0m : (decimal)thumbsUpInTop / top.Count;
            bool? passed = arguments.Baseline ? null : precision >= arguments.Threshold;

            var metrics = new JsonObject
            {
                ["mode"] = arguments.Baseline ? "baseline" : "gate",
                ["cases"] = arguments.Cases.Count,
                ["precisionAt5"] = precision,
                ["thumbsUpInTop5"] = thumbsUpInTop,
                ["thumbsUpCutByPrefilter"] = tally.ThumbsUpCutByPrefilter,
                ["thumbsUpCutByHardFilter"] = tally.ThumbsUpCutByHardFilter,
                ["thumbsUpCutByScreening"] = tally.ThumbsUpCutByScreening,
                ["scored"] = scores.Count,
                ["failed"] = tally.Failed,
                ["costUsd"] = tally.Cost,
                ["callsWithoutReportedCost"] = tally.CallsWithoutCost,
                ["models"] = new JsonObject
                {
                    ["extraction"] = arguments.ExtractionModel,
                    ["screening"] = arguments.ScreeningModel,
                    ["ranking"] = arguments.RankingModel,
                    ["embeddings"] = arguments.EmbeddingModel,
                },
                ["prefilterTopN"] = arguments.PrefilterTopN,
                ["threshold"] = arguments.Threshold,
                ["passed"] = passed,
            };
            await File.WriteAllTextAsync(arguments.OutFile, metrics.ToJsonString(EvalExtractionCommand.MetricsJson), cancellationToken)
                .ConfigureAwait(false);

            LogSummary(logger, arguments.Cases.Count, scores.Count, tally.Failed, tally.Cost, tally.CallsWithoutCost);
            var status = passed switch
            {
                null => "baseline",
                true => "passed",
                false => "below_threshold",
            };
            var report = new List<string>
            {
                "mode=" + (arguments.Baseline ? "baseline" : "gate"),
                string.Create(CultureInfo.InvariantCulture, $"cases={arguments.Cases.Count}"),
                string.Create(CultureInfo.InvariantCulture, $"precision_at_5={Math.Round(precision, 4)}"),
                string.Create(CultureInfo.InvariantCulture, $"thumbs_up_in_top_5={thumbsUpInTop}"),
                string.Create(CultureInfo.InvariantCulture, $"thumbs_up_cut_by_hard_filter={tally.ThumbsUpCutByHardFilter}"),
                string.Create(CultureInfo.InvariantCulture, $"thumbs_up_cut_by_prefilter={tally.ThumbsUpCutByPrefilter}"),
                string.Create(CultureInfo.InvariantCulture, $"thumbs_up_cut_by_screening={tally.ThumbsUpCutByScreening}"),
                string.Create(CultureInfo.InvariantCulture, $"scored={scores.Count}"),
                string.Create(CultureInfo.InvariantCulture, $"failed={tally.Failed}"),
                string.Create(CultureInfo.InvariantCulture, $"cost_usd={tally.Cost}"),
                string.Create(CultureInfo.InvariantCulture, $"calls_without_reported_cost={tally.CallsWithoutCost}"),
                "screening_model=" + arguments.ScreeningModel,
                "ranking_model=" + arguments.RankingModel,
                "embedding_model=" + arguments.EmbeddingModel,
                string.Create(CultureInfo.InvariantCulture, $"threshold={arguments.Threshold}"),
                "status=" + status,
            };
            foreach (var line in report)
            {
                await stdout.WriteLineAsync(line).ConfigureAwait(false);
            }

            return passed == false ? EvalExtractionCommand.BelowThreshold : EvalExtractionCommand.Succeeded;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Operational failure (LlmNotConfiguredException included): only the exception type is logged.
            LogFailed(logger, exception.GetType().Name);
            await stdout.WriteLineAsync("status=failed").ConfigureAwait(false);
            return EvalExtractionCommand.OperationalFailure;
        }
    }

    /// <summary>
    /// Gate mode up to strong scoring, in <see cref="RankingJob"/>'s order: the hard filter, the vector prefilter for
    /// any remaining offers (offers public, the profile with the profile-data marker), then one screening call per
    /// kept offer. Returns the offers that reach strong scoring, in dataset order.
    /// </summary>
    private static async Task<List<RankingCase>> GateCandidatesAsync(
        IServiceProvider services, Arguments arguments, ProfileSnapshot profile, Tally tally, CancellationToken cancellationToken)
    {
        var due = new List<RankingCase>();
        foreach (var rankingCase in arguments.Cases)
        {
            if (HardFilter.Evaluate(rankingCase.Offer, profile.Profile.DealBreakers).Passed)
            {
                due.Add(rankingCase);
            }
            else if (rankingCase.ThumbsUp)
            {
                tally.ThumbsUpCutByHardFilter++;
            }
        }

        if (due.Count > 0)
        {
            var embeddings = services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var offerTexts = due.Select(c => DeduplicationJob.CanonicalText(c.Offer.Title, c.Offer.Company, c.Offer.RequiredSkills, c.Payload));
            var offerVectors = new List<Embedding<float>>(due.Count);
            var batchSize = services.GetRequiredService<LlmOptions>().EmbeddingLimits().MaxBatchSize;
            // One provider request per batch: the generator otherwise sums costs and hides unpriced requests.
            foreach (var batch in offerTexts.Chunk(batchSize))
            {
                var vectors = await embeddings.GenerateAsync(batch, new EmbeddingGenerationOptions { ModelId = arguments.EmbeddingModel }, cancellationToken)
                    .ConfigureAwait(false);
                AccountCost(vectors.AdditionalProperties, tally);
                if (vectors.Count != batch.Length)
                {
                    throw new InvalidOperationException("The embedding generator returned the wrong number of offer vectors.");
                }

                offerVectors.AddRange(vectors);
            }

            var profileVectors = await embeddings.GenerateAsync(
                [RankingJob.ProfileEmbeddingText(profile)],
                new EmbeddingGenerationOptions { ModelId = arguments.EmbeddingModel }.WithProfileData(),
                cancellationToken).ConfigureAwait(false);
            AccountCost(profileVectors.AdditionalProperties, tally);
            if (profileVectors.Count != 1)
            {
                throw new InvalidOperationException("The embedding generator returned the wrong number of profile vectors.");
            }

            var profileVector = profileVectors[0].Vector.ToArray();
            var kept = due
                .Select((c, i) => (Case: c, Distance: CosineDistance(offerVectors[i].Vector.Span, profileVector)))
                .OrderBy(x => x.Distance)
                .ThenBy(x => x.Case.Id, StringComparer.Ordinal)
                .Take(arguments.PrefilterTopN)
                .Select(x => x.Case)
                .ToHashSet();
            tally.ThumbsUpCutByPrefilter = due.Count(c => c.ThumbsUp && !kept.Contains(c));
            due = due.Where(kept.Contains).ToList();
        }

        var screeningClient = services.GetRequiredKeyedService<IChatClient>(LlmSteps.Screening);
        var screeningPrompt = arguments.ScreeningPrompt ?? OfferScreen.SystemPrompt;
        var passed = new List<RankingCase>();
        foreach (var rankingCase in due)
        {
            if (await ScreenAsync(screeningClient, screeningPrompt, profile, rankingCase, arguments, tally, cancellationToken).ConfigureAwait(false) == ScreeningFit.Reject)
            {
                if (rankingCase.ThumbsUp)
                {
                    tally.ThumbsUpCutByScreening++;
                }
            }
            else
            {
                passed.Add(rankingCase);
            }
        }

        return passed;
    }

    /// <summary>One screening call, never retried; a failed request or an invalid answer falls through (null).</summary>
    private static async Task<ScreeningFit?> ScreenAsync(
        IChatClient client, string systemPrompt, ProfileSnapshot profile, RankingCase rankingCase, Arguments arguments, Tally tally, CancellationToken cancellationToken)
    {
        var options = new ChatOptions { ResponseFormat = ScreeningAnswerParser.ResponseFormat, ModelId = arguments.ScreeningModel }.WithProfileData();
        ChatResponse response;
        try
        {
            response = await client.GetResponseAsync(RankingJob.Messages(profile, rankingCase.Offer, rankingCase.Payload, systemPrompt), options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LlmRequestFailedException or LlmInputTooLargeException)
        {
            return null;
        }

        AccountCost(response.AdditionalProperties, tally);
        return ScreeningAnswerParser.Parse(response.Text).Fit;
    }

    /// <summary>Strong scoring with up to the pinned attempts; null when no valid answer came back.</summary>
    private static async Task<int?> ScoreAsync(
        IChatClient client, string systemPrompt, ProfileSnapshot profile, RankingCase rankingCase, Arguments arguments, Tally tally, CancellationToken cancellationToken)
    {
        // Pinned to English, so eval runs stay comparable and need no owner setting.
        var messages = RankingJob.Messages(profile, rankingCase.Offer, rankingCase.Payload, systemPrompt, AppLanguage.En);
        for (var attempt = 0; attempt < arguments.RankingMaxAttempts; attempt++)
        {
            var options = new ChatOptions { ResponseFormat = RankingAnswerParser.ResponseFormat, ModelId = arguments.RankingModel }.WithProfileData();
            ChatResponse response;
            try
            {
                response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is LlmRequestFailedException or LlmInputTooLargeException)
            {
                return null;
            }

            AccountCost(response.AdditionalProperties, tally);
            if (RankingAnswerParser.Parse(response.Text).Answer is { } answer)
            {
                return answer.Score;
            }
        }

        return null;
    }

    private static void AccountCost(AdditionalPropertiesDictionary? properties, Tally tally)
    {
        if (EvalExtractionCommand.ReportedCost(properties) is { } cost)
        {
            tally.Cost += cost;
        }
        else
        {
            tally.CallsWithoutCost++;
        }
    }

    private static double CosineDistance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
        {
            throw new InvalidOperationException("The offer and profile vectors differ in dimensions.");
        }

        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            normA += a[i] * (double)a[i];
            normB += b[i] * (double)b[i];
        }

        // A zero vector is compared like pgvector's NaN distance: after every comparable one.
        return normA == 0 || normB == 0 ? double.MaxValue : 1 - (dot / (Math.Sqrt(normA) * Math.Sqrt(normB)));
    }

    private static Arguments Invalid(string reason) =>
        new(false, reason, string.Empty, false, string.Empty, string.Empty, string.Empty, string.Empty, null, null, 0, 0, 0m, null, []);

    /// <summary>Reads one JSONL case; any malformed shape is a refusal, never a thrown parse error with case text.</summary>
    private static bool TryReadCase(string line, out RankingCase rankingCase)
    {
        rankingCase = null!;
        try
        {
            using var document = JsonDocument.Parse(line);
            return TryReadFields(document.RootElement, out rankingCase);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private static bool TryReadFields(JsonElement root, out RankingCase rankingCase)
    {
        rankingCase = null!;
        if (root.ValueKind != JsonValueKind.Object
            || !EvalExtractionCommand.NonBlankString(root, "id", out var id)
            || !EvalExtractionCommand.NonBlankString(root, "label", out var label) || label is not ("up" or "down")
            || !EvalExtractionCommand.NonBlankString(root, "payload", out var payload)
            || !root.TryGetProperty("offer", out var fields) || fields.ValueKind != JsonValueKind.Object
            || !EvalExtractionCommand.NonBlankString(fields, "title", out var title)
            || !EvalExtractionCommand.NonBlankString(fields, "url", out var url)
            || !OptionalString(fields, "company", out var company)
            || !OptionalString(fields, "seniority", out var seniority)
            || !OptionalString(fields, "workMode", out var workMode)
            || !OptionalString(fields, "postedDate", out var postedDate)
            || !OptionalStrings(fields, "contractTypes", out var contractTypes)
            || !OptionalStrings(fields, "locations", out var locations)
            || !OptionalStrings(fields, "requiredSkills", out var requiredSkills)
            || !OptionalStrings(fields, "niceToHaveSkills", out var niceToHaveSkills)
            || !OptionalRanges(fields, out var salaryRanges))
        {
            return false;
        }

        DateOnly? posted = null;
        if (postedDate is not null)
        {
            if (!DateOnly.TryParseExact(postedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return false;
            }

            posted = date;
        }

        var offer = new Offer(title, url, 0)
        {
            Company = company,
            Seniority = seniority,
            WorkMode = workMode,
            PostedDate = posted,
            ContractTypes = contractTypes,
            Locations = locations,
            RequiredSkills = requiredSkills,
            NiceToHaveSkills = niceToHaveSkills,
            SalaryRanges = salaryRanges,
        };
        rankingCase = new RankingCase(id, label == "up", offer, payload);
        return true;
    }

    private static bool OptionalString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString();
        return true;
    }

    private static bool OptionalStrings(JsonElement element, string name, out List<string> values)
    {
        values = [];
        if (!element.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                return false;
            }

            values.Add(item.GetString() ?? string.Empty);
        }

        return true;
    }

    private static bool OptionalRanges(JsonElement element, out List<SalaryRange> ranges)
    {
        ranges = [];
        if (!element.TryGetProperty("salaryRanges", out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !EvalExtractionCommand.NonBlankString(item, "contractType", out var contractType)
                || !EvalExtractionCommand.NonBlankString(item, "currency", out var currency) || currency.Length != 3
                || !EvalExtractionCommand.NonBlankString(item, "period", out var periodName)
                || !ProfileParser.TryParsePeriod(periodName, out var period)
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

            ranges.Add(new SalaryRange(contractType, min, max, currency, period));
        }

        return true;
    }

    private sealed class Tally
    {
        public int ThumbsUpCutByHardFilter { get; set; }

        public int ThumbsUpCutByPrefilter { get; set; }

        public int ThumbsUpCutByScreening { get; set; }

        public int Failed { get; set; }

        public decimal Cost { get; set; }

        public int CallsWithoutCost { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval ranking: {Cases} cases, {Scored} scored, {Failed} failed; cost {CostUsd} USD, {CallsWithoutReportedCost} calls without reported cost")]
    private static partial void LogSummary(ILogger logger, int cases, int scored, int failed, decimal costUsd, int callsWithoutReportedCost);

    [LoggerMessage(Level = LogLevel.Error, Message = "Eval ranking failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
