using System.Text.Json;

namespace JobRadar.Worker.MarketEval;

/// <summary>The kind of answer a question expects.</summary>
public enum MarketEvalQuestionKind
{
    /// <summary>The answer must cite the expected offer URLs.</summary>
    Sources,

    /// <summary>The answer must show an SQL-computed number within tolerance of the expected value.</summary>
    Aggregate,

    /// <summary>The archive cannot answer; the service must say NotEnoughData.</summary>
    NotEnoughData,
}

/// <summary>The expected SQL-computed number and the absolute tolerance it may differ by (0 by default).</summary>
public sealed record MarketEvalExpectedNumber(double Value, double Tolerance);

/// <summary>One question from the set file: its id, text, kind and the expected sources or number.</summary>
public sealed record MarketEvalQuestion(
    string Id,
    string Question,
    MarketEvalQuestionKind Kind,
    IReadOnlyList<string> ExpectedSources,
    MarketEvalExpectedNumber? ExpectedNumber);

/// <summary>A set file that cannot be used; the reason is a content-free code, never file content.</summary>
public sealed class MarketEvalSetException : Exception
{
    public MarketEvalSetException(string reason)
        : base(reason) => Reason = reason;

    /// <summary>The content-free reason code (invalid_json, empty_set, missing_id, ...).</summary>
    public string Reason { get; }
}

/// <summary>Loads and validates the question-set JSON file (docs/MARKET_EVAL.md).</summary>
public static class MarketEvalSet
{
    private static readonly JsonSerializerOptions FileJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>Reads the set at <paramref name="path"/>; throws <see cref="MarketEvalSetException"/> with a reason code.</summary>
    public static IReadOnlyList<MarketEvalQuestion> Load(string path)
    {
        SetFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SetFile>(File.ReadAllText(path), FileJson);
        }
        catch (JsonException)
        {
            throw new MarketEvalSetException("invalid_json");
        }

        if (file?.Questions is not { Count: > 0 } questions)
        {
            throw new MarketEvalSetException("empty_set");
        }

        var loaded = new List<MarketEvalQuestion>();
        foreach (var question in questions)
        {
            if (string.IsNullOrWhiteSpace(question.Id))
            {
                throw new MarketEvalSetException("missing_id");
            }

            if (string.IsNullOrWhiteSpace(question.Question))
            {
                throw new MarketEvalSetException("missing_question");
            }

            var kind = question.Kind switch
            {
                "sources" => MarketEvalQuestionKind.Sources,
                "aggregate" => MarketEvalQuestionKind.Aggregate,
                "not_enough_data" => MarketEvalQuestionKind.NotEnoughData,
                _ => throw new MarketEvalSetException("unknown_kind"),
            };

            IReadOnlyList<string> expectedSources = [];
            MarketEvalExpectedNumber? expectedNumber = null;
            if (kind == MarketEvalQuestionKind.Sources)
            {
                if (question.ExpectedSources is not { Count: > 0 })
                {
                    throw new MarketEvalSetException("missing_expected_sources");
                }

                // A null or blank entry would reach the scorer or silently skew recall (review of #131).
                foreach (var source in question.ExpectedSources)
                {
                    if (string.IsNullOrWhiteSpace(source))
                    {
                        throw new MarketEvalSetException("invalid_expected_source");
                    }
                }

                expectedSources = question.ExpectedSources;
            }

            if (kind == MarketEvalQuestionKind.Aggregate)
            {
                if (question.ExpectedNumber is not { } number)
                {
                    throw new MarketEvalSetException("missing_expected_number");
                }

                // An explicit value is required: a missing one must not silently score against 0 (review of #131).
                if (number.Value is not { } value)
                {
                    throw new MarketEvalSetException("missing_expected_number_value");
                }

                expectedNumber = new MarketEvalExpectedNumber(value, number.Tolerance ?? 0);
            }

            loaded.Add(new MarketEvalQuestion(question.Id, question.Question, kind, expectedSources, expectedNumber));
        }

        return loaded;
    }

    /// <summary>The kind's name in the set file and the report.</summary>
    public static string KindName(MarketEvalQuestionKind kind) => kind switch
    {
        MarketEvalQuestionKind.Sources => "sources",
        MarketEvalQuestionKind.Aggregate => "aggregate",
        _ => "not_enough_data",
    };

    private sealed class SetFile
    {
        public List<QuestionFile>? Questions { get; set; }
    }

    private sealed class QuestionFile
    {
        public string? Id { get; set; }

        public string? Question { get; set; }

        public string? Kind { get; set; }

        public List<string>? ExpectedSources { get; set; }

        public NumberFile? ExpectedNumber { get; set; }
    }

    private sealed class NumberFile
    {
        public double? Value { get; set; }

        public double? Tolerance { get; set; }
    }
}
