using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Grounding;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace JobRadar.Api.Tests.Grounding;

/// <summary>
/// #140 AC4, AC6: ApplicationHelper over the real database material (offer lookup, MaterialIndexer, MaterialRetriever)
/// against Postgres, with a fake embedding generator and a scripted chat client. No material means no model call; a
/// closed guard means no database command, no embedding call and no model call.
/// </summary>
public sealed class ApplicationHelperStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Model = "fake/embed-a";
    private static readonly DateTimeOffset At = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoCvAndNoMaterialTheResultIsNotEnoughMaterialAndTheChatModelIsNotCalled()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        var guard = OpenGuard(db);
        var embeddings = new FakeEmbeddingGenerator();
        using var chat = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""{"claims":[]}"""));
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await Helper(context, guard, embeddings, chat).GenerateAsync(offerId, includeCoverLetter: true, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.NotEnoughMaterial, result.Status);
        Assert.Empty(result.FitClaims);
        Assert.Empty(result.TalkingPoints);
        Assert.Empty(result.CoverLetter);
        Assert.Empty(chat.Calls);
        Assert.Empty(embeddings.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedTheResultIsLockedAndNothingIsQueriedEmbeddedOrSent()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db);
        var guard = Guard(db, FixedEnvironmentVariables.Production(), PrivateDataTestSettings.Open());
        var embeddings = new FakeEmbeddingGenerator();
        using var chat = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""{"claims":[]}"""));
        var commands = new CountingCommandInterceptor();
        await using var context = new OfferDbContext(
            new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql(db).AddInterceptors(commands).Options);

        var result = await Helper(context, guard, embeddings, chat).GenerateAsync(offerId, includeCoverLetter: false, CancellationToken.None);

        Assert.Equal(ApplicationHelperStatus.Locked, result.Status);
        Assert.Equal(PrivateDataLockReason.Production, result.LockReason);
        Assert.Equal(0, commands.Count);
        Assert.Empty(embeddings.Calls);
        Assert.Empty(chat.Calls);
    }

    private static ApplicationHelper Helper(
        OfferDbContext context, PrivateDataGuard guard, FakeEmbeddingGenerator embeddings, ScriptedChatClient chat)
    {
        var options = new LlmOptions { Embeddings = new LlmModelOptions { Model = Model } };
        var material = new ApplicationHelperMaterial(
            context, guard, new MaterialIndexer(context, guard, embeddings, options), new MaterialRetriever(context, embeddings, options, guard));
        return new ApplicationHelper(guard, material, chat, new EmbeddedPromptProvider());
    }

    private static PrivateDataGuard OpenGuard(string db) =>
        Guard(db, FixedEnvironmentVariables.Staging(), PrivateDataTestSettings.Open());

    private static PrivateDataGuard Guard(string db, IEnvironmentVariableReader environment, Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:JobRadar"] = db;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new PrivateDataGuard(environment, configuration, new NamedHostEnvironment(Environments.Production));
    }

    private static async Task<long> SeedOfferAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var payload = new JsonObject { ["content"] = "Fictional offer description." }.ToJsonString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", At, payload, hash);
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var offer = new Offer("Fictional AI engineer", $"https://example.test/offers/{Guid.NewGuid():N}", raw.Id)
        {
            RequiredSkills = ["LangGraph"],
        };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        return offer.Id;
    }

    /// <summary>The prompt provider without Langfuse: every name resolves to its embedded copy.</summary>
    private sealed class EmbeddedPromptProvider : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }
}
