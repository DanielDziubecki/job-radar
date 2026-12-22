using System.Diagnostics;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Grounding;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Grounding;

[CollectionDefinition(nameof(ApplicationHelperTelemetryGroup), DisableParallelization = true)]
public sealed class ApplicationHelperTelemetryGroup;

/// <summary>
/// #140: ApplicationHelper with a fake material seam (offer + retrieved chunks) and a scripted chat client. Only
/// grounded, cited claims reach the result; the cover letter follows its flag; no material or no grounded claim gives
/// NotEnoughMaterial; the single call is profile data with the resolved prompt; the span carries no content.
/// </summary>
[Collection(nameof(ApplicationHelperTelemetryGroup))]
public sealed class ApplicationHelperTests
{
    private const string C1Text = "Led the fictional payments team through a Kubernetes migration.";
    private const string C2Text = "Built a fictional event-driven invoicing service in .NET.";

    private const string FitC1 = """{"text":"Led a Kubernetes migration for a payments team.","section":"fit","citations":["c1"]}""";
    private const string UncitedPoint = """{"text":"Speaks five languages fluently.","section":"talking_point","citations":[]}""";
    private const string UnknownPoint = """{"text":"Won a fictional hackathon award.","section":"talking_point","citations":["c9"]}""";
    private const string PointC2 = """{"text":"Mention the event-driven invoicing service.","section":"talking_point","citations":["c2"]}""";
    private const string LetterOne = """{"text":"I led a payments team through a Kubernetes migration.","section":"cover_letter","citations":["c1"]}""";
    private const string LetterTwo = """{"text":"I built an event-driven invoicing service in .NET.","section":"cover_letter","citations":["c2"]}""";
    private const string LetterUngrounded = """{"text":"I am a world-class orator.","section":"cover_letter","citations":["c1"]}""";

    private static readonly RetrievedChunk[] Chunks =
    [
        new("c1", "CV", C1Text, 0.9),
        new("c2", "project: Invoicing", C2Text, 0.8),
    ];

    // ---- AC1: only cited, grounded claims reach the result -------------------------------------------------------

    [Fact]
    public async Task OnlyCitedGroundedClaimsReachTheResultInAnswerOrder()
    {
        using var client = Reply(Claims(FitC1, UncitedPoint, UnknownPoint, PointC2));

        var result = await Helper(client).GenerateAsync(7, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.Answered, result.Status);
        var fit = Assert.Single(result.FitClaims);
        Assert.Equal("Led a Kubernetes migration for a payments team.", fit.Text);
        Assert.Equal(["c1"], fit.CitedChunkIds);
        var point = Assert.Single(result.TalkingPoints);
        Assert.Equal("Mention the event-driven invoicing service.", point.Text);
        Assert.Equal(["c2"], point.CitedChunkIds);
        Assert.Empty(result.CoverLetter);
        Assert.Equal(1, result.RemovedCounts["no_citation"]);
        Assert.Equal(1, result.RemovedCounts["unknown_chunk"]);
        Assert.Null(result.FailureReason);
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("five languages", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("hackathon", serialized, StringComparison.Ordinal);
    }

    // ---- AC2: the cover letter flag off gives no letter ---------------------------------------------------------

    [Fact]
    public async Task WithTheCoverLetterFlagOffNoLetterIsAskedForOrReturned()
    {
        using var client = Reply(Claims(FitC1, LetterOne, LetterTwo));

        var result = await Helper(client).GenerateAsync(7, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.Answered, result.Status);
        Assert.Single(result.FitClaims);
        Assert.Empty(result.CoverLetter);
        using var input = JsonDocument.Parse(Assert.Single(client.Calls).Messages[1].Text);
        Assert.False(input.RootElement.GetProperty("include_cover_letter").GetBoolean());
    }

    // ---- AC3: the cover letter flag on keeps a fully grounded letter, all or nothing -----------------------------

    [Fact]
    public async Task WithTheCoverLetterFlagOnAGroundedLetterIsKeptInOrder()
    {
        using var client = Reply(Claims(FitC1, LetterOne, LetterTwo));

        var result = await Helper(client).GenerateAsync(7, includeCoverLetter: true, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.Answered, result.Status);
        Assert.Equal(
            ["I led a payments team through a Kubernetes migration.", "I built an event-driven invoicing service in .NET."],
            result.CoverLetter.Select(c => c.Text));
        using var input = JsonDocument.Parse(Assert.Single(client.Calls).Messages[1].Text);
        Assert.True(input.RootElement.GetProperty("include_cover_letter").GetBoolean());
    }

    [Fact]
    public async Task OneUngroundedLetterSentenceDropsTheWholeLetterButKeepsTheOtherClaims()
    {
        using var client = Reply(Claims(FitC1, LetterOne, LetterUngrounded, PointC2));

        var result = await Helper(client).GenerateAsync(7, includeCoverLetter: true, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.Answered, result.Status);
        Assert.Empty(result.CoverLetter);
        Assert.Single(result.FitClaims);
        Assert.Single(result.TalkingPoints);
        Assert.Equal(1, result.RemovedCounts["cover_letter_incomplete"]);
        Assert.Equal(1, result.RemovedCounts["no_overlap"]);
    }

    // ---- AC4 (unit): zero retrieved chunks means no model call --------------------------------------------------

    [Fact]
    public async Task WithNoRetrievedChunksTheResultIsNotEnoughMaterialAndTheModelIsNotCalled()
    {
        using var client = Reply(Claims(FitC1));

        var result = await Helper(client, new FakeMaterial(SampleOffer(), [])).GenerateAsync(7, includeCoverLetter: true, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.NotEnoughMaterial, result.Status);
        Assert.Equal(ApplicationHelperResult.NoMaterialReason, result.FailureReason);
        Assert.Empty(result.FitClaims);
        Assert.Empty(result.TalkingPoints);
        Assert.Empty(result.CoverLetter);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task AnUnknownOfferIdGivesOfferNotFoundWithoutAModelCall()
    {
        using var client = Reply(Claims(FitC1));

        var result = await Helper(client, new FakeMaterial(null, Chunks)).GenerateAsync(404, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.OfferNotFound, result.Status);
        Assert.Empty(client.Calls);
    }

    // ---- AC5: no grounded claim, or an unusable answer, gives NotEnoughMaterial with a fixed reason -------------

    [Theory]
    [InlineData("""{"claims":[{"text":"Speaks five languages fluently.","section":"fit","citations":[]},{"text":"Speaks five languages fluently.","section":"talking_point","citations":["c1"]}]}""", "no_grounded_claims")]
    [InlineData("""{"claims":[]}""", "no_grounded_claims")]
    [InlineData("Speaks five languages fluently, not JSON.", "answer_not_json")]
    [InlineData("", "answer_empty")]
    [InlineData("""{"claims":[{"text":"Speaks five languages fluently.","section":"bio","citations":["c1"]}]}""", "claim_section_unknown")]
    public async Task UngroundedOrUnusableAnswersGiveNotEnoughMaterialWithAFixedReasonAndTheCost(string answer, string reason)
    {
        using var client = Reply(answer, cost: 0.0031);

        var result = await Helper(client).GenerateAsync(7, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.NotEnoughMaterial, result.Status);
        Assert.Equal(reason, result.FailureReason);
        Assert.Equal(0.0031m, result.CostUsd);
        Assert.Empty(result.FitClaims);
        Assert.Empty(result.TalkingPoints);
        Assert.Empty(result.CoverLetter);
        Assert.DoesNotContain("five languages", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.Single(client.Calls);
    }

    // ---- AC6 (unit): a closed guard gives Locked before the material is read ------------------------------------

    [Fact]
    public async Task AClosedGuardGivesLockedWithItsReasonAndReadsNoMaterial()
    {
        using var client = Reply(Claims(FitC1));
        var material = new FakeMaterial(SampleOffer(), Chunks);
        var guard = new PrivateDataGuard(FixedEnvironmentVariables.Production(),
            new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
            new NamedHostEnvironment("Production"));

        var result = await new ApplicationHelper(guard, material, client, new FixedPrompts())
            .GenerateAsync(7, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.Locked, result.Status);
        Assert.Equal(PrivateDataLockReason.Production, result.LockReason);
        Assert.Equal(0, material.Loads);
        Assert.Empty(client.Calls);
    }

    // ---- AC7: one profile-data JSON call with the resolved prompt and the typed input ---------------------------

    [Fact]
    public async Task SendsOneProfileDataJsonCallWithTheResolvedPromptOfferFlagAndChunks()
    {
        using var client = Reply(Claims(FitC1), cost: 0.0042);
        var prompts = new FixedPrompts();

        var result = await Helper(client, prompts: prompts).GenerateAsync(7, includeCoverLetter: true, CancellationToken.None);

        Assert.Equal(0.0042m, result.CostUsd);
        Assert.Equal(["application-helper"], prompts.Requested);
        var call = Assert.Single(client.Calls);
        Assert.True(call.ProfileData);
        Assert.IsType<ChatResponseFormatJson>(call.Options?.ResponseFormat);
        Assert.Collection(call.Messages,
            system => Assert.Equal((ChatRole.System, FixedPrompts.Text), (system.Role, system.Text)),
            user => Assert.Equal(ChatRole.User, user.Role));
        using var input = JsonDocument.Parse(call.Messages[1].Text);
        var offer = input.RootElement.GetProperty("offer");
        Assert.Equal("Fictional AI engineer", offer.GetProperty("title").GetString());
        Assert.Equal("Cardboard Systems", offer.GetProperty("company").GetString());
        Assert.Equal("Senior", offer.GetProperty("seniority").GetString());
        Assert.Equal(["Kubernetes"], offer.GetProperty("required_skills").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(["Go"], offer.GetProperty("nice_to_have_skills").EnumerateArray().Select(s => s.GetString()));
        Assert.True(input.RootElement.GetProperty("include_cover_letter").GetBoolean());
        Assert.Equal(
            [("c1", C1Text), ("c2", C2Text)],
            input.RootElement.GetProperty("chunks").EnumerateArray()
                .Select(c => (c.GetProperty("id").GetString(), c.GetProperty("text").GetString())));
    }

    // ---- AC8: the span carries only metadata and counts; the redaction covers the chunks -------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheHelperSpanAndLogsCarryNoMaterialOrClaimTextAndTheRedactionCoversEveryChunk(bool grounded)
    {
        var chunkCanary = TelemetryCanary.Create();
        var claimCanary = TelemetryCanary.Create();
        var chunkText = $"Led the fictional {chunkCanary} payments migration to Kubernetes.";
        RetrievedChunk[] chunks = [new("c1", "CV", chunkText, 0.9)];
        var claim = grounded
            ? $$"""{"text":"Led {{claimCanary}} payments migration to Kubernetes.","section":"fit","citations":["c1"]}"""
            : $$"""{"text":"Says {{claimCanary}}.","section":"fit","citations":[]}""";
        var spans = new List<Activity>();
        var activitySource = JobRadarActivitySources.ActivitySource;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == activitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == ApplicationHelper.SpanName)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var logs = new CollectingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var redaction = new ProfileRedactionState();
        using var client = Reply(Claims(claim));
        var prompts = new FixedPrompts(new PromptResolution("application-helper", FixedPrompts.Text, "3", "langfuse"));

        var result = await new ApplicationHelper(OpenGuard(), new FakeMaterial(SampleOffer(), chunks), client, prompts, redaction)
            .GenerateAsync(7, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(grounded ? ApplicationHelperStatus.Answered : ApplicationHelperStatus.NotEnoughMaterial, result.Status);
        var span = Assert.Single(spans);
        var tags = span.TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value, StringComparer.Ordinal);
        Assert.Equal(
            new[]
            {
                PromptResolution.NameTag, PromptResolution.VersionTag, PromptResolution.SourceTag,
                ApplicationHelper.ChunkCountTag, ApplicationHelper.KeptCountTag, ApplicationHelper.RemovedCountTag,
                ApplicationHelper.OutcomeTag,
            }.Order(),
            tags.Keys.Order());
        Assert.Equal("application-helper", tags[PromptResolution.NameTag]);
        Assert.Equal(3, tags[PromptResolution.VersionTag]);
        Assert.Equal(1, tags[ApplicationHelper.ChunkCountTag]);
        Assert.Equal(grounded ? 1 : 0, tags[ApplicationHelper.KeptCountTag]);
        Assert.Equal(grounded ? 0 : 1, tags[ApplicationHelper.RemovedCountTag]);
        Assert.Equal(grounded ? "answered" : "no_grounded_claims", tags[ApplicationHelper.OutcomeTag]);
        Assert.Empty(span.Events);
        foreach (var canary in new[] { chunkCanary.Value, claimCanary.Value })
        {
            Assert.All(tags.Values, value => Assert.DoesNotContain(canary, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal));
            Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(canary, text, StringComparison.Ordinal)));
        }

        Assert.True(redaction.Matcher.Matches(chunkText));
    }

    private static string Claims(params string[] claims) => $$"""{"claims":[{{string.Join(',', claims)}}]}""";

    private static ScriptedChatClient Reply(string answer, double? cost = null) =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer, cost));

    private static Offer SampleOffer() => new("Fictional AI engineer", "https://example.test/fictional-offer", 1)
    {
        Company = "Cardboard Systems",
        Seniority = "Senior",
        RequiredSkills = ["Kubernetes"],
        NiceToHaveSkills = ["Go"],
    };

    private static ApplicationHelper Helper(IChatClient client, FakeMaterial? material = null, FixedPrompts? prompts = null) =>
        new(OpenGuard(), material ?? new FakeMaterial(SampleOffer(), Chunks), client, prompts ?? new FixedPrompts());

    private static PrivateDataGuard OpenGuard() => new(
        FixedEnvironmentVariables.Staging(),
        new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
        new NamedHostEnvironment("Staging"));

    /// <summary>The material seam with a fixed offer (null: unknown) and chunks; counts its loads.</summary>
    private sealed class FakeMaterial(Offer? offer, IReadOnlyList<RetrievedChunk> chunks) : IApplicationHelperMaterial
    {
        public int Loads { get; private set; }

        public Task<HelperMaterial?> LoadAsync(long offerId, CancellationToken cancellationToken)
        {
            Loads++;
            return Task.FromResult(offer is null ? null : new HelperMaterial(offer, chunks));
        }
    }

    /// <summary>A prompt provider that resolves every name to one fixed text and records the names asked for.</summary>
    private sealed class FixedPrompts(PromptResolution? resolution = null) : IPromptProvider
    {
        public const string Text = "A separately resolved application helper prompt.";

        public List<string> Requested { get; } = [];

        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken)
        {
            Requested.Add(name);
            return Task.FromResult(resolution ?? PromptResolution.Embedded(name, Text));
        }
    }
}
