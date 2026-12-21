using System.Diagnostics;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Worker.Tests.Cv;

[CollectionDefinition(nameof(CvTailorTelemetryGroup), DisableParallelization = true)]
public sealed class CvTailorTelemetryGroup;

[Collection(nameof(CvTailorTelemetryGroup))]
public sealed class CvTailorTests
{
    private const string CvText = """
        Experience
        Developer, Kite Works (2018–2021)
        - Maintained a task scheduler.
        - Reviewed release notes.
        Engineer, Paper Harbor (2021–2024)
        - Co-led  a Kubernetes migration.
        - Provided basic Linux support.
        """;

    private static PromptResolution Prompt => PromptResolution.Embedded("tailoring", "Resolved prompt for a fictional CV.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReordersOnlySelectedSourceLinesAndKeepsTheirEntryHeadings(bool fromDocx)
    {
        var cv = fromDocx ? new CvTextExtractor().Extract("cv.docx", CvFixtures.Docx(CvText)).Text ?? string.Empty : CvText;
        using var client = Reply("""
            {"blocks":[{"block_id":"b6","quote":"- Co-led  a Kubernetes migration."},{"block_id":"b3","quote":"- Maintained a task scheduler."}]}
            """, cost: 0.00042);

        var result = await OpenTailor().TailorAsync(client, Prompt, cv, SampleOffer(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.FailureReason);
        Assert.Empty(result.RemovedCounts);
        Assert.Equal(0.00042m, result.CostUsd);
        Assert.Collection(result.Statements,
            statement => Assert.Equal(new TailoredStatement("b6", "Engineer, Paper Harbor (2021–2024)", "- Co-led  a Kubernetes migration.", "- Co-led  a Kubernetes migration."), statement),
            statement => Assert.Equal(new TailoredStatement("b3", "Developer, Kite Works (2018–2021)", "- Maintained a task scheduler.", "- Maintained a task scheduler."), statement));
        using var userMessage = JsonDocument.Parse(Assert.Single(client.Calls).Messages[1].Text);
        Assert.Equal(["b1", "b2", "b3", "b4", "b5", "b6", "b7"],
            userMessage.RootElement.GetProperty("blocks").EnumerateArray().Select(block => block.GetProperty("block_id").GetString()));
    }

    [Fact]
    public async Task IgnoresInventedFieldsAndRejectsAnInventedQuoteWithARealId()
    {
        using var client = Reply("""
            {"blocks":[
                {"block_id":"b3","quote":"- Maintained a task scheduler.","skill":"Rust","employer":"Fabricated Co","tenure":"30 years","project":"Skyhook"},
                {"block_id":"b6","quote":"Built Skyhook in Rust for Fabricated Co for 30 years."}
            ]}
            """);

        var result = await OpenTailor().TailorAsync(client, Prompt, CvText, SampleOffer(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.FailureReason);
        Assert.Equal(new TailoredStatement("b3", "Developer, Kite Works (2018–2021)", "- Maintained a task scheduler.", "- Maintained a task scheduler."),
            Assert.Single(result.Statements));
        Assert.Equal(KeyValuePair.Create("quote_mismatch", 1), Assert.Single(result.RemovedCounts));
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task RejectsUnknownAndAlteredBlocksButKeepsWhitespaceEquivalentQuotes()
    {
        using var client = Reply("""
            {"blocks":[
                {"block_id":"b9","quote":"- Maintained a task scheduler."},
                {"block_id":"b5","quote":"Engineer (2021–2024)"},
                {"block_id":"b7","quote":"- Provided Linux support."},
                {"block_id":"b6","quote":"- Współprowadził migrację Kubernetes."},
                {"block_id":"b3","quote":"- Looked after a scheduling tool."},
                {"block_id":"b4","quote":"- Reviewed release notes!"},
                {"block_id":"b6","quote":" \t-  Co-led a Kubernetes migration.\n"}
            ]}
            """);

        var result = await OpenTailor().TailorAsync(client, Prompt, CvText, SampleOffer(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.FailureReason);
        Assert.Equal(new TailoredStatement("b6", "Engineer, Paper Harbor (2021–2024)", "- Co-led  a Kubernetes migration.", "- Co-led  a Kubernetes migration."),
            Assert.Single(result.Statements));
        Assert.Equal(2, result.RemovedCounts.Count);
        Assert.Equal(1, result.RemovedCounts["unknown_block"]);
        Assert.Equal(5, result.RemovedCounts["quote_mismatch"]);
        Assert.Single(client.Calls);
    }

    [Theory]
    [InlineData("""{"blocks":[{"block_id":"b3","quote":"Made up."}]}""", "no_valid_blocks", "quote_mismatch")]
    [InlineData("""{"blocks":[null,{"block_id":"b3","quote":false}]}""", "no_valid_blocks", "")]
    [InlineData("""{"blocks":[]}""", "no_valid_blocks", "")]
    [InlineData("", "answer_empty", "")]
    [InlineData("That is not JSON.", "answer_not_json", "")]
    [InlineData("""{"other":[]}""", "answer_invalid_shape", "")]
    [InlineData("""{"blocks":{}}""", "answer_invalid_shape", "")]
    [InlineData("[]", "answer_invalid_shape", "")]
    public async Task UnusableAnswersFailWithNoStatements(string answer, string reason, string removal)
    {
        using var client = Reply(answer, cost: 0.00042);

        var result = await OpenTailor().TailorAsync(client, Prompt, CvText, SampleOffer(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(reason, result.FailureReason);
        Assert.Empty(result.Statements);
        Assert.Equal(0.00042m, result.CostUsd);
        if (removal.Length > 0)
        {
            Assert.Equal(KeyValuePair.Create(removal, 1), Assert.Single(result.RemovedCounts));
        }

        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task RepeatedValidBlocksAreKeptOnlyAtTheirFirstPosition()
    {
        using var client = Reply("""
            {"blocks":[
                {"block_id":"b6","quote":"- Co-led a Kubernetes migration."},
                {"block_id":"b3","quote":"- Maintained a task scheduler."},
                {"block_id":"b6","quote":"- Co-led  a Kubernetes migration."}
            ]}
            """);

        var result = await OpenTailor().TailorAsync(client, Prompt, CvText, SampleOffer(), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.FailureReason);
        Assert.Equal(["b6", "b3"], result.Statements.Select(statement => statement.BlockId));
        Assert.Equal(KeyValuePair.Create("duplicate", 1), Assert.Single(result.RemovedCounts));
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task SendsResolvedPromptAndTypedContextInOnePrivateSchemaConstrainedCall()
    {
        const string cv = "  Profile\r\n\r\n \t\n  - Builds tools.   \r- Tests releases.";
        using var client = Reply("""{"blocks":[{"block_id":"b2","quote":"- Builds tools."}]}""");
        var prompt = PromptResolution.Embedded("tailoring", "A separately resolved system prompt.");

        var result = await OpenTailor().TailorAsync(client, prompt, cv, SampleOffer(), CancellationToken.None);

        Assert.True(result.Succeeded);
        var call = Assert.Single(client.Calls);
        Assert.Collection(call.Messages,
            system => Assert.Equal((ChatRole.System, prompt.Text), (system.Role, system.Text)),
            user => Assert.Equal(ChatRole.User, user.Role));
        Assert.True(call.ProfileData);
        var format = Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        var schema = Assert.IsType<JsonElement>(format.Schema);
        var pick = schema.GetProperty("properties").GetProperty("blocks").GetProperty("items");
        Assert.Equal(["block_id", "quote"], pick.GetProperty("required").EnumerateArray().Select(property => property.GetString()));

        using var input = JsonDocument.Parse(call.Messages[1].Text);
        var offer = input.RootElement.GetProperty("offer");
        Assert.Equal("Platform engineer", offer.GetProperty("title").GetString());
        Assert.Equal("Cardboard Systems", offer.GetProperty("company").GetString());
        Assert.Equal("Senior", offer.GetProperty("seniority").GetString());
        Assert.Equal("Kubernetes", Assert.Single(offer.GetProperty("required_skills").EnumerateArray()).GetString());
        Assert.Equal("Go", Assert.Single(offer.GetProperty("nice_to_have_skills").EnumerateArray()).GetString());
        Assert.Equal(5, offer.EnumerateObject().Count());
        Assert.Equal(new (string?, string?, string?)[]
        {
            ("b1", null, "Profile"),
            ("b2", "Profile", "- Builds tools."),
            ("b3", "Profile", "- Tests releases."),
        }, input.RootElement.GetProperty("blocks").EnumerateArray().Select(block => (
            block.GetProperty("block_id").GetString(), block.GetProperty("heading").GetString(), block.GetProperty("text").GetString())));
    }

    [Theory]
    [InlineData("""{"blocks":[{"block_id":"b3","quote":"- Maintained a task scheduler."},{"block_id":"b9","quote":"fabricated example"}]}""", 1, 1, "succeeded")]
    [InlineData("""{"blocks":[{"block_id":"b9","quote":"fabricated example"}]}""", 0, 1, "no_valid_blocks")]
    public async Task TailoringSpanReportsOnlyPromptMetadataCountsAndOutcome(string answer, int kept, int removed, string outcome)
    {
        var spans = new List<Activity>();
        var activitySource = JobRadarActivitySources.ActivitySource;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == activitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "cv.tailor")
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var offer = SampleOffer();
        using var client = Reply(answer);
        var prompt = new PromptResolution("tailoring", "Fixture prompt body", "19", "langfuse");

        var result = await OpenTailor().TailorAsync(client, prompt, CvText, offer, CancellationToken.None);

        Assert.Equal(kept > 0, result.Succeeded);
        Assert.Single(client.Calls);
        var tags = Assert.Single(spans).TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value, StringComparer.Ordinal);
        Assert.Equal("tailoring", tags[PromptResolution.NameTag]);
        Assert.Equal(19, tags[PromptResolution.VersionTag]);
        Assert.Equal("langfuse", tags[PromptResolution.SourceTag]);
        Assert.Equal(7, tags["jobradar.cv.block_count"]);
        Assert.Equal(kept, tags["jobradar.cv.kept_count"]);
        Assert.Equal(removed, tags["jobradar.cv.removed_count"]);
        Assert.Equal(outcome, tags["jobradar.cv.outcome"]);
        Assert.Equal(7, tags.Count);
        string?[] privateValues = [.. CvText.Split('\n'), offer.Title, offer.Company, offer.Seniority,
            .. offer.RequiredSkills, .. offer.NiceToHaveSkills, answer, prompt.Text];
        Assert.All(tags.Values.OfType<string>(), tag => Assert.All(privateValues.OfType<string>(), value =>
            Assert.DoesNotContain(value, tag, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ProductionGuardStopsTheRequestBeforeAnyPrivateDataIsSent()
    {
        var guard = new PrivateDataGuard(FixedEnvironmentVariables.Production(),
            new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
            new NamedHostEnvironment("Production"));
        using var client = Reply("""{"blocks":[]}""");

        await Assert.ThrowsAsync<PrivateDataLockedException>(() =>
            new CvTailor(guard).TailorAsync(client, Prompt, CvText, SampleOffer(), CancellationToken.None));

        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task ModelRequestFailurePropagatesUnchangedWithoutRetry()
    {
        var failure = new LlmRequestFailedException(503, "request_failed");
        using var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(failure));

        var propagated = await Assert.ThrowsAsync<LlmRequestFailedException>(() =>
            OpenTailor().TailorAsync(client, Prompt, CvText, SampleOffer(), CancellationToken.None));

        Assert.Same(failure, propagated);
        Assert.Single(client.Calls);
    }

    private static ScriptedChatClient Reply(string answer, double? cost = null) =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer, cost));

    private static Offer SampleOffer() => new("Platform engineer", "https://example.test/fictional-offer", 1)
    {
        Company = "Cardboard Systems",
        Seniority = "Senior",
        RequiredSkills = ["Kubernetes"],
        NiceToHaveSkills = ["Go"],
    };

    private static CvTailor OpenTailor() => new(new PrivateDataGuard(
        FixedEnvironmentVariables.Staging(),
        new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
        new NamedHostEnvironment("Staging")));
}
