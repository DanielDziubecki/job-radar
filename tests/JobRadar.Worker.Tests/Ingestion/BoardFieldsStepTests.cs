using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary><see cref="BoardFieldsStep"/> over a scripted chat client (#291 AC1–AC6). No network.</summary>
public sealed class BoardFieldsStepTests
{
    // A synthetic board kind with search fields: no product kind has any since #366.
    private const string Board = "SyntheticBoard";

    private static readonly string[] BoardFieldNames = ["categories", "cities", "workplaceType"];

    private static SourceCriteria Confirmed(BoardField? onFirst = null) => new(
    [
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work", null, onFirst),
        new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET"),
        new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 100 PLN per hour", new SalaryFloor(100m, "PLN", SalaryPeriod.Hour)),
    ]);

    private const string TwoFields = """
        {
          "fields": [
            { "id": "c2", "name": "categories", "value": "net", "covers_fully": true },
            { "id": "c1", "name": "workplaceType", "value": "remote", "covers_fully": true }
          ]
        }
        """;

    // ---- AC1 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AValidAnswerAddsItsFieldsToTheConfirmedCriteriaWithoutChangingThem()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(TwoFields));

        var result = await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        Assert.Null(result.FallbackReason);
        AssertSameCriteria(Confirmed(), result.Criteria);
        Assert.Equal(new BoardField("workplaceType", "remote", true), result.Criteria.Criteria[0].BoardField);
        Assert.Equal(new BoardField("categories", "net", true), result.Criteria.Criteria[1].BoardField);
        Assert.Null(result.Criteria.Criteria[2].BoardField);
    }

    [Fact]
    public async Task TheCallIsOneMarkedStructuredRequestCarryingTheCriteriaAndTheBoardsFields()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(TwoFields));

        await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        var call = Assert.Single(client.Calls);
        Assert.True(call.ProfileData);
        Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        Assert.Contains(call.Messages, m => m.Role == ChatRole.System && m.Text == BoardFieldsStep.SystemPrompt);
        var user = Assert.Single(call.Messages, m => m.Role == ChatRole.User).Text;
        foreach (var expected in new[] { "\"c1\"", "\"c2\"", "\"c3\"", "Fully remote work", ".NET", "At least 100 PLN per hour" })
        {
            Assert.Contains(expected, user, StringComparison.Ordinal);
        }

        Assert.All(BoardFieldNames, field => Assert.Contains($"\"{field}\"", user, StringComparison.Ordinal));
    }

    // ---- AC2 ------------------------------------------------------------------------------------------------

    public static TheoryData<string> IgnoredEntries => new()
    {
        // an id that is not among the confirmed criteria
        """{ "id": "c9", "name": "workplaceType", "value": "remote", "covers_fully": true }""",
        // a field that is not on this board's list (it is No Fluff Jobs' field)
        """{ "id": "c3", "name": "technology", "value": "net", "covers_fully": true }""",
        // a blank value
        """{ "id": "c3", "name": "categories", "value": "  ", "covers_fully": false }""",
    };

    [Theory]
    [MemberData(nameof(IgnoredEntries))]
    public async Task AnEntryWithAnUnknownIdAFieldOffTheListOrABlankValueAddsNothingAndTheOthersStay(string entry)
    {
        var answer = $$"""
            { "fields": [ { "id": "c2", "name": "categories", "value": "net", "covers_fully": true }, {{entry}} ] }
            """;
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        Assert.Null(result.FallbackReason);
        AssertSameCriteria(Confirmed(), result.Criteria);
        Assert.Null(result.Criteria.Criteria[0].BoardField);
        Assert.Equal(new BoardField("categories", "net", true), result.Criteria.Criteria[1].BoardField);
        Assert.Null(result.Criteria.Criteria[2].BoardField);
        Assert.Equal(1, result.FieldsAdded);
        Assert.Equal(1, result.EntriesIgnored);
    }

    [Fact]
    public async Task AnIdNamedTwiceGetsNoFieldAndBothEntriesCountAsIgnored()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {
              "fields": [
                { "id": "c1", "name": "workplaceType", "value": "remote", "covers_fully": true },
                { "id": "c1", "name": "workplaceType", "value": "hybrid", "covers_fully": false }
              ]
            }
            """));

        var result = await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        Assert.Null(result.FallbackReason);
        Assert.All(result.Criteria.Criteria, c => Assert.Null(c.BoardField));
        Assert.Equal((0, 2), (result.FieldsAdded, result.EntriesIgnored));
    }

    // ---- AC3 ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("42")]
    public async Task AnAnswerThatIsNotAJsonObjectFallsBackAsInvalid(string answer)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        AssertFellBack(result, BoardFieldsFallbacks.AnswerInvalid);
    }

    public static TheoryData<string> OutOfSchemaAnswers => new()
    {
        // a missing list
        """{ }""",
        // an extra property on the root, and on an entry
        """{ "fields": [], "note": "extra" }""",
        """{ "fields": [ { "id": "c1", "name": "workplaceType", "value": "remote", "covers_fully": true, "x": 1 } ] }""",
        // wrong types
        """{ "fields": "c1" }""",
        """{ "fields": [ { "id": 1, "name": "workplaceType", "value": "remote", "covers_fully": true } ] }""",
        """{ "fields": [ { "id": "c1", "name": "workplaceType", "value": "remote", "covers_fully": "yes" } ] }""",
        // a missing property on an entry
        """{ "fields": [ { "id": "c1", "name": "workplaceType", "value": "remote" } ] }""",
    };

    [Theory]
    [MemberData(nameof(OutOfSchemaAnswers))]
    public async Task AnAnswerThatBreaksTheSchemaFallsBackAsOutOfSchemaEvenNextToValidEntries(string answer)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        AssertFellBack(result, BoardFieldsFallbacks.AnswerOutOfSchema);
    }

    // ---- AC4 ------------------------------------------------------------------------------------------------

    public static TheoryData<string, string> CallFailures() => new()
    {
        { "request", BoardFieldsFallbacks.RequestFailed },
        { "timeout", BoardFieldsFallbacks.RequestFailed },
        { "too-large", BoardFieldsFallbacks.InputTooLarge },
        { "not-configured", BoardFieldsFallbacks.NotConfigured },
    };

    [Theory]
    [MemberData(nameof(CallFailures))]
    public async Task AFailedCallFallsBackWithItsReasonAndNoException(string failure, string expected)
    {
        Exception exception = failure switch
        {
            "request" => new LlmRequestFailedException(500, "test"),
            "too-large" => new LlmInputTooLargeException(LlmSteps.SourceFilter, LlmLimits.MaxInputTokensSetting(LlmSteps.SourceFilter)),
            "not-configured" => new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.SourceFilter), "is blank"),
            _ => new TaskCanceledException("timed out"),
        };
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(exception));

        var result = await Step(client).AddAsync(Confirmed(), Board, CancellationToken.None);

        AssertFellBack(result, expected);
    }

    [Fact]
    public async Task ACancellationTheCallerRequestedReachesTheCaller()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new OperationCanceledException(cancellation.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Step(client).AddAsync(Confirmed(), Board, cancellation.Token));
    }

    // ---- AC5 ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(RssOfferSource.KindName)]
    [InlineData("NoSuchBoard")]
    public async Task ABoardKindWithNoFieldListMakesNoCallAndFallsBackAsNoBoardFields(string kind)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(TwoFields));

        var result = await Step(client).AddAsync(Confirmed(), kind, CancellationToken.None);

        AssertFellBack(result, BoardFieldsFallbacks.NoBoardFields);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData(OfferSource.JustJoinItKind)]
    [InlineData(OfferSource.NoFluffJobsKind)]
    [InlineData(OfferSource.BoardKind)]
    public async Task NoProductBoardKindHasAFieldListSoTheStepMakesNoCallAndFallsBackAsNoBoardFields(string kind)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(TwoFields));

        var result = await new BoardFieldsStep(client, new EmbeddedOnlyPrompts()).AddAsync(Confirmed(), kind, CancellationToken.None);

        AssertFellBack(result, BoardFieldsFallbacks.NoBoardFields);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task EmptyConfirmedCriteriaMakeNoCallAndFallBackAsNoCriteria()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(TwoFields));

        var result = await Step(client).AddAsync(new SourceCriteria([]), Board, CancellationToken.None);

        Assert.Equal(BoardFieldsFallbacks.NoCriteria, result.FallbackReason);
        Assert.Empty(result.Criteria.Criteria);
        Assert.Empty(client.Calls);
    }

    // ---- AC6 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AFallbackDropsABoardFieldTheConfirmedCriteriaAlreadyCarried()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("not json"));
        var confirmed = Confirmed(onFirst: new BoardField("workplaceType", "office", false));

        var result = await Step(client).AddAsync(confirmed, Board, CancellationToken.None);

        Assert.Equal(BoardFieldsFallbacks.AnswerInvalid, result.FallbackReason);
        AssertSameCriteria(confirmed, result.Criteria);
        Assert.All(result.Criteria.Criteria, c => Assert.Null(c.BoardField));
    }

    [Fact]
    public async Task ABoardKindWithNoFieldListAlsoDropsABoardFieldTheConfirmedCriteriaAlreadyCarried()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(TwoFields));
        var confirmed = Confirmed(onFirst: new BoardField("workplaceType", "office", false));

        var result = await Step(client).AddAsync(confirmed, RssOfferSource.KindName, CancellationToken.None);

        AssertSameCriteria(confirmed, result.Criteria);
        Assert.All(result.Criteria.Criteria, c => Assert.Null(c.BoardField));
    }

    private static void AssertFellBack(BoardFieldsResult result, string reason)
    {
        Assert.Equal(reason, result.FallbackReason);
        AssertSameCriteria(Confirmed(), result.Criteria);
        Assert.All(result.Criteria.Criteria, c => Assert.Null(c.BoardField));
    }

    private static void AssertSameCriteria(SourceCriteria expected, SourceCriteria actual) =>
        Assert.Equal(
            expected.Criteria.Select(c => (c.Id, c.Kind, c.Description, c.Salary)),
            actual.Criteria.Select(c => (c.Id, c.Kind, c.Description, c.Salary)));

    private static BoardFieldsStep Step(IChatClient client) => new(client, new EmbeddedOnlyPrompts())
    {
        FieldLookup = kind => kind == Board ? BoardFieldNames : [],
    };

    /// <summary>A prompt provider without Langfuse keys: always the embedded copy.</summary>
    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }
}
