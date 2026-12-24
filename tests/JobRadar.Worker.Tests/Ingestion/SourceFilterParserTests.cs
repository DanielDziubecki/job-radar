using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary><see cref="SourceFilterParser"/> over a scripted chat client (#238 AC1–AC5, AC11). No network.</summary>
public sealed class SourceFilterParserTests
{
    private const string Filter = "tylko zdalnie, remote zarobki na b2b od 100zł/h";
    // A synthetic board kind with search fields: no product kind has any since #366.
    private const string Board = "SyntheticBoard";

    private static readonly string[] BoardFieldNames = ["categories", "cities", "workplaceType"];

    private const string ThreeCriteria = """
        {
          "criteria": [
            { "kind": "WorkMode", "description": "Fully remote work", "salary": null, "board_field": null },
            { "kind": "Contract", "description": "A B2B contract", "salary": null, "board_field": null },
            { "kind": "SalaryFloor", "description": "At least 100 PLN per hour", "salary": { "amount": 100, "currency": "PLN", "period": "Hour" }, "board_field": null }
          ],
          "unusable": []
        }
        """;

    [Fact]
    public async Task ARemoteB2bFilterWithAnHourlyFloorGivesThreeDescribedCriteriaInOrder()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(ThreeCriteria));

        var result = await Parser(client).ParseAsync(Filter, Board, AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        var criteria = Assert.IsType<SourceCriteria>(result.Criteria).Criteria;
        Assert.Equal([SourceCriterionKind.WorkMode, SourceCriterionKind.Contract, SourceCriterionKind.SalaryFloor], criteria.Select(c => c.Kind));
        var salary = Assert.IsType<SalaryFloor>(criteria[2].Salary);
        Assert.Equal((100m, "PLN", SalaryPeriod.Hour), (salary.Amount, salary.Currency, salary.Period));
        Assert.All(criteria, c => Assert.False(string.IsNullOrWhiteSpace(c.Description)));
        Assert.All(criteria, c => Assert.False(string.IsNullOrWhiteSpace(c.Id)));
        Assert.Equal(3, criteria.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(result.Unusable);
    }

    [Fact]
    public async Task TheCallIsOneMarkedStructuredRequestCarryingTheFilterText()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(ThreeCriteria));

        await Parser(client).ParseAsync(Filter, Board, AppLanguage.Pl, CancellationToken.None);

        var call = Assert.Single(client.Calls);
        Assert.True(call.ProfileData);
        Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        Assert.Contains(call.Messages, m => m.Role == ChatRole.User && m.Text.Contains("remote zarobki na b2b od 100", StringComparison.Ordinal));
        Assert.Contains(call.Messages, m => m.Role == ChatRole.System && m.Text == SourceFilterParser.SystemPrompt);
    }

    [Fact]
    public async Task APartTheModelMarksUnusableIsReturnedAsItAppearsInTheFilterText()
    {
        const string filter = "Tylko zdalnie, Z fajnym zespołem";
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {
              "criteria": [ { "kind": "WorkMode", "description": "Fully remote work", "salary": null, "board_field": null } ],
              "unusable": ["z fajnym zespołem"]
            }
            """));

        var result = await Parser(client).ParseAsync(filter, Board, AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["Z fajnym zespołem"], result.Unusable);
        Assert.Equal(SourceCriterionKind.WorkMode, Assert.Single(result.Criteria!.Criteria).Kind);
    }

    [Fact]
    public async Task AnAnswerWithOnlyUnusablePartsIsASuccessWithNoCriteria()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""{ "criteria": [], "unusable": ["z fajnym zespołem"] }"""));

        var result = await Parser(client).ParseAsync("z fajnym zespołem", Board, AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(result.Criteria!.Criteria);
        Assert.Equal(["z fajnym zespołem"], result.Unusable);
    }

    [Fact]
    public async Task ABoardFieldFromTheBoardsListIsKeptWithItsCoverage()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {
              "criteria": [ { "kind": "Skill", "description": ".NET as the main stack", "salary": null, "board_field": { "name": "categories", "value": "net", "covers_fully": true } } ],
              "unusable": []
            }
            """));

        var result = await Parser(client).ParseAsync("tylko .NET", Board, AppLanguage.Pl, CancellationToken.None);

        Assert.Equal(new BoardField("categories", "net", true), Assert.Single(result.Criteria!.Criteria).BoardField);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("\"criteria\"")]
    [InlineData("42")]
    public async Task AnAnswerThatIsNotAJsonObjectFailsAsInvalidWithNoCriteria(string answer)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Parser(client).ParseAsync(Filter, Board, AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, SourceFilterFailures.AnswerInvalid);
    }

    public static TheoryData<string> OutOfSchemaAnswers => new()
    {
        // an unknown kind
        Answer("""{ "kind": "Teleport", "description": "Beam me up", "salary": null, "board_field": null }"""),
        // a salary floor without an amount
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": { "currency": "PLN", "period": "Hour" }, "board_field": null }"""),
        // a salary floor without a salary
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": null, "board_field": null }"""),
        // an amount of 0 and below
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": { "amount": 0, "currency": "PLN", "period": "Hour" }, "board_field": null }"""),
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": { "amount": -5, "currency": "PLN", "period": "Hour" }, "board_field": null }"""),
        // a currency that isn't three letters
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": { "amount": 100, "currency": "zł", "period": "Hour" }, "board_field": null }"""),
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": { "amount": 100, "currency": "PLNN", "period": "Hour" }, "board_field": null }"""),
        // an unknown period
        Answer("""{ "kind": "SalaryFloor", "description": "Pay", "salary": { "amount": 100, "currency": "PLN", "period": "Week" }, "board_field": null }"""),
        // a salary on a non-salary kind
        Answer("""{ "kind": "Contract", "description": "B2B", "salary": { "amount": 100, "currency": "PLN", "period": "Hour" }, "board_field": null }"""),
        // a blank description
        Answer("""{ "kind": "Contract", "description": "  ", "salary": null, "board_field": null }"""),
        // an extra property on a criterion, and on the root
        Answer("""{ "kind": "Contract", "description": "B2B", "salary": null, "board_field": null, "id": "x" }"""),
        """{ "criteria": [], "unusable": [], "note": "extra" }""",
        // a board field not in that board's list
        Answer("""{ "kind": "Skill", "description": ".NET", "salary": null, "board_field": { "name": "technology", "value": "net", "covers_fully": true } }"""),
        // an unusable part that doesn't occur in the filter text
        """{ "criteria": [], "unusable": ["z fajnym zespołem"] }""",
        // a missing list
        """{ "criteria": [] }""",
    };

    [Theory]
    [MemberData(nameof(OutOfSchemaAnswers))]
    public async Task AnAnswerThatBreaksTheSchemaFailsAsOutOfSchemaWithNoCriteriaEvenNextToValidOnes(string answer)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Parser(client).ParseAsync(Filter, Board, AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, SourceFilterFailures.AnswerOutOfSchema);
    }

    public static TheoryData<string, string> CallFailures() => new()
    {
        { "request", SourceFilterFailures.RequestFailed },
        { "too-large", SourceFilterFailures.InputTooLarge },
        { "not-configured", SourceFilterFailures.NotConfigured },
        { "timeout", SourceFilterFailures.RequestFailed },
    };

    [Theory]
    [MemberData(nameof(CallFailures))]
    public async Task AFailedCallGivesItsFailureCodeWithNoCriteriaAndNoException(string failure, string expected)
    {
        Exception exception = failure switch
        {
            "request" => new LlmRequestFailedException(500, "test"),
            "too-large" => new LlmInputTooLargeException(LlmSteps.SourceFilter, LlmLimits.MaxInputTokensSetting(LlmSteps.SourceFilter)),
            "not-configured" => new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.SourceFilter), "is blank"),
            _ => new TaskCanceledException("timed out"),
        };
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(exception));

        var result = await Parser(client).ParseAsync(Filter, Board, AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, expected);
    }

    [Fact]
    public async Task ACancellationTheCallerRequestedReachesTheCaller()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new OperationCanceledException(cancellation.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Parser(client).ParseAsync(Filter, Board, AppLanguage.Pl, cancellation.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t")]
    public async Task ABlankFilterFailsAsFilterBlankWithoutACall(string filter)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(ThreeCriteria));

        var result = await Parser(client).ParseAsync(filter, Board, AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, SourceFilterFailures.FilterBlank);
        Assert.Empty(client.Calls);
    }

    // ---- #305: descriptions in the owner's language; board values stay in the board's form ----------------

    [Theory]
    [InlineData("tylko zdalnie, b2b od 100zł/h", AppLanguage.Pl, "Polish")]
    [InlineData("remote only, b2b from 100 PLN/h", AppLanguage.Pl, "Polish")]
    [InlineData("tylko zdalnie, remote zarobki na b2b od 100zł/h", AppLanguage.Pl, "Polish")]
    [InlineData("tylko zdalnie, b2b od 100zł/h", AppLanguage.En, "English")]
    [InlineData("remote only, b2b from 100 PLN/h", AppLanguage.En, "English")]
    [InlineData("tylko zdalnie, remote zarobki na b2b od 100zł/h", AppLanguage.En, "English")]
    public async Task TheRequestAsksForDescriptionsInTheOwnersLanguageWhateverLanguageTheFilterIsIn(string filter, AppLanguage language, string expected)
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(ThreeCriteria));

        await Parser(client).ParseAsync(filter, Board, language, CancellationToken.None);

        var call = Assert.Single(client.Calls);
        Assert.Contains(call.Messages, m => m.Role == ChatRole.System && m.Text == SourceFilterParser.SystemPrompt);
        using var input = JsonDocument.Parse(Assert.Single(call.Messages, m => m.Role == ChatRole.User).Text);
        var root = input.RootElement;
        Assert.Equal(expected, root.GetProperty("language").GetString());
        Assert.Equal(filter, root.GetProperty("filter_text").GetString());
        Assert.Equal(Board, root.GetProperty("board").GetString());
        Assert.Equal(BoardFieldNames, root.GetProperty("board_fields").EnumerateArray().Select(f => f.GetString()!));
    }

    [Theory]
    [InlineData(OfferSource.JustJoinItKind)]
    [InlineData(OfferSource.NoFluffJobsKind)]
    [InlineData(OfferSource.BoardKind)]
    public void NoBoardKindHasSearchFieldsAnyMore(string kind)
    {
        Assert.Empty(SourceFilterParser.FieldsOf(kind));
    }

    [Fact]
    public async Task AJustJoinItFilterIsReadWithNoBoardFieldsOffered()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(ThreeCriteria));

        var result = await new SourceFilterParser(client, new EmbeddedOnlyPrompts()).ParseAsync(Filter, OfferSource.JustJoinItKind, AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        using var input = JsonDocument.Parse(Assert.Single(Assert.Single(client.Calls).Messages, m => m.Role == ChatRole.User).Text);
        Assert.Empty(input.RootElement.GetProperty("board_fields").EnumerateArray());
    }

    [Fact]
    public void ThePromptAsksForDescriptionsInTheGivenLanguageInsteadOfEnglish()
    {
        var prompt = SourceFilterParser.SystemPrompt;

        Assert.DoesNotContain("a short sentence in English", prompt, StringComparison.Ordinal);
        Assert.Contains("`language`", prompt, StringComparison.Ordinal);
        Assert.Contains("a short sentence in `language`", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePromptKeepsBoardValuesInTheBoardsOwnFormWhateverLanguageTheOwnerWroteIn()
    {
        Assert.Contains("always in the board's own form, whatever language the owner wrote in", SourceFilterParser.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePromptStillAsksForUnusablePartsCopiedExactly()
    {
        Assert.Contains("copied exactly as\nit appears in `filter_text`", SourceFilterParser.SystemPrompt.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AppLanguage.Pl, "Praca wyłącznie zdalna", "Umowa B2B", "Co najmniej 100 PLN za godzinę")]
    [InlineData(AppLanguage.En, "Praca wyłącznie zdalna", "Umowa B2B", "Co najmniej 100 PLN za godzinę")]
    [InlineData(AppLanguage.Pl, "Fully remote work", "A B2B contract", "At least 100 PLN per hour")]
    [InlineData(AppLanguage.En, "Fully remote work", "A B2B contract", "At least 100 PLN per hour")]
    public async Task DescriptionsInPolishOrEnglishPassValidationAndAreKeptAsGiven(AppLanguage language, string remote, string contract, string floor)
    {
        var answer = $$"""
            {
              "criteria": [
                { "kind": "WorkMode", "description": "  {{remote}} ", "salary": null, "board_field": null },
                { "kind": "Contract", "description": "{{contract}}", "salary": null, "board_field": null },
                { "kind": "SalaryFloor", "description": "{{floor}}", "salary": { "amount": 100, "currency": "PLN", "period": "Hour" }, "board_field": null }
              ],
              "unusable": []
            }
            """;
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Parser(client).ParseAsync(Filter, Board, language, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal([remote, contract, floor], result.Criteria!.Criteria.Select(c => c.Description));
    }

    [Fact]
    public async Task APolishAnswerWithAnUnusablePartMissingFromTheFilterFailsAsOutOfSchema()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {
              "criteria": [ { "kind": "WorkMode", "description": "Praca wyłącznie zdalna", "salary": null, "board_field": null } ],
              "unusable": ["ze świetnym zespołem"]
            }
            """));

        var result = await Parser(client).ParseAsync("Tylko zdalnie, z fajnym zespołem", Board, AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, SourceFilterFailures.AnswerOutOfSchema);
    }

    [Fact]
    public async Task APolishAnswerWithAnUnusablePartInOtherCaseReturnsItAsInTheFilter()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {
              "criteria": [ { "kind": "WorkMode", "description": "Praca wyłącznie zdalna", "salary": null, "board_field": null } ],
              "unusable": ["z fajnym zespołem"]
            }
            """));

        var result = await Parser(client).ParseAsync("Tylko zdalnie, Z Fajnym zespołem", Board, AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["Z Fajnym zespołem"], result.Unusable);
        Assert.Equal("Praca wyłącznie zdalna", Assert.Single(result.Criteria!.Criteria).Description);
    }

    // ---- #291 AC7: the no-board parse never returns a board field -------------------------------------------

    [Fact]
    public async Task TheNoBoardParseOffersNoBoardFieldsAndDropsABoardFieldTheModelReturnsAnyway()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {
              "criteria": [ { "kind": "Skill", "description": ".NET as the main stack", "salary": null, "board_field": { "name": "categories", "value": "net", "covers_fully": true } } ],
              "unusable": []
            }
            """));

        var result = await Parser(client).ParseWithoutBoardFieldsAsync("tylko .NET", AppLanguage.Pl, CancellationToken.None);

        Assert.True(result.Succeeded);
        var criterion = Assert.Single(result.Criteria!.Criteria);
        Assert.Equal((SourceCriterionKind.Skill, ".NET as the main stack"), (criterion.Kind, criterion.Description));
        Assert.Null(criterion.BoardField);
        var user = Assert.Single(Assert.Single(client.Calls).Messages, m => m.Role == ChatRole.User).Text;
        Assert.Contains("\"board_fields\":[]", user, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNoBoardParseOfABlankFilterFailsAsFilterBlankWithoutACall()
    {
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(ThreeCriteria));

        var result = await Parser(client).ParseWithoutBoardFieldsAsync("  ", AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, SourceFilterFailures.FilterBlank);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [MemberData(nameof(CallFailures))]
    public async Task TheNoBoardParseOfAFailedCallGivesItsFailureCode(string failure, string expected)
    {
        Exception exception = failure switch
        {
            "request" => new LlmRequestFailedException(500, "test"),
            "too-large" => new LlmInputTooLargeException(LlmSteps.SourceFilter, LlmLimits.MaxInputTokensSetting(LlmSteps.SourceFilter)),
            "not-configured" => new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.SourceFilter), "is blank"),
            _ => new TaskCanceledException("timed out"),
        };
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(exception));

        var result = await Parser(client).ParseWithoutBoardFieldsAsync(Filter, AppLanguage.Pl, CancellationToken.None);

        AssertFailed(result, expected);
    }

    private static string Answer(string criterion) => $$"""
        {
          "criteria": [
            { "kind": "WorkMode", "description": "Fully remote work", "salary": null, "board_field": null },
            {{criterion}}
          ],
          "unusable": []
        }
        """;

    private static void AssertFailed(SourceFilterResult result, string reason)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(reason, result.FailureReason);
        Assert.Null(result.Criteria);
        Assert.Empty(result.Unusable);
    }

    private static SourceFilterParser Parser(IChatClient client) => new(client, new EmbeddedOnlyPrompts())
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
