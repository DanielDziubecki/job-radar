extern alias Api;

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ApiProgram = Api::Program;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// The owner's /sources page in the real API host and the real scheduled worker host over one migrated Postgres
/// database: a feed saved through the form is read by the next daily run and its result shows on the page. Only the
/// feed transport (a fake that serves one synthetic RSS item) and the model clients (scripted) are replaced.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class SourcesRoundTripTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string FeedUrl = "https://feeds.example.test/round-trip.xml";
    private const string FeedName = "Fictional round-trip feed";

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-roundtrip-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFeedSavedOnTheSourcesPageIsArchivedByTheScheduledDailyRunAndItsFetchResultShowsOnReload()
    {
        var marker = $"synthetic-roundtrip-{Guid.NewGuid():N}";
        var guid = $"urn:synthetic:{marker}";
        var offerUrl = $"https://jobs.example.test/offers/{marker}";
        var database = await postgres.CreateMigratedDatabaseAsync();
        var feed = new FakeFeedTransport(FeedUrl, $"""
            <rss version="2.0"><channel><title>Synthetic feed</title>
              <item><guid>{guid}</guid><link>{offerUrl}</link><title>Synthetic Engineer</title><description>Synthetic offer {marker}</description></item>
            </channel></rss>
            """);
        var clock = new ScheduleClock();
        using var worker = BuildWorker(database, clock, feed, marker);
        await using var google = new FakeGoogle();
        await using var api = CreateApi(database, google);
        var browser = new TestBrowser(api.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        }));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        OfferSource source;
        await worker.StartAsync(timeout.Token);
        try
        {
            // AC1: the worker waits for its 06:00 run while the owner saves the feed through the rendered form.
            await clock.Ready.Task.WaitAsync(timeout.Token);
            Assert.Empty(await SourcesAsync(database));
            using var empty = await browser.GetAsync("/sources");
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            var token = FormToken(await empty.Content.ReadAsStringAsync(), "/sources");
            using var save = await browser.PostFormAsync("/sources",
            [
                new("__RequestVerificationToken", token), new("Name", FeedName), new("Kind", OfferSource.RssKind),
                new("Url", FeedUrl), new("Filter", ""), new("Enabled", "true"),
            ]);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            using var before = await browser.GetAsync("/sources");
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            var pending = SourceRow(await before.Content.ReadAsStringAsync(), FeedName);
            Assert.Contains(">Enabled</span>", pending, StringComparison.Ordinal);
            Assert.Contains("Never fetched", pending, StringComparison.Ordinal);
            Assert.DoesNotContain("<time", pending, StringComparison.Ordinal);
            source = Assert.Single(await SourcesAsync(database));
            Assert.Equal((OfferSource.RssKind, FeedUrl, true), (source.Kind, source.Url, source.Enabled));
            Assert.Empty(feed.Requests);
            Assert.Equal(0, await RawOfferCountAsync(database));

            // AC2: the clock reaches RunAt and the scheduled run reads the saved feed.
            clock.Advance(TimeSpan.FromMinutes(1));
            while ((await FindAsync(database, source.Id)).LastRunAt is null)
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal([new Uri(FeedUrl)], feed.Requests);
        Assert.Empty(feed.Rejected);
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            var raw = Assert.Single(await context.RawOffers.AsNoTracking().ToListAsync());
            Assert.Equal((source.ArchiveKey, guid), (raw.Source, raw.ExternalId));
            using var payload = JsonDocument.Parse(raw.Payload);
            Assert.Equal(offerUrl, payload.RootElement.GetProperty("url").GetString());
        }

        // AC3: the owner reloads /sources in the same session and sees the run's outcome.
        using var after = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        var fetched = SourceRow(await after.Content.ReadAsStringAsync(), FeedName);
        Assert.Contains(">Last fetch</span>", fetched, StringComparison.Ordinal);
        Assert.Contains("1 Jun 2027, 06:00 UTC", fetched, StringComparison.Ordinal);
        Assert.Contains("<strong>1</strong> offers read", fetched, StringComparison.Ordinal);
        Assert.DoesNotContain("Last fetch failed", fetched, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch-code", fetched, StringComparison.Ordinal);
        Assert.DoesNotContain("Never fetched", fetched, StringComparison.Ordinal);
    }

    /// <summary>
    /// The real worker host over the shipped appsettings.json, scheduled at 06:00 UTC on a fake clock, with the
    /// production RSS factory replaced by one over <paramref name="feed"/> and scripted model clients.
    /// </summary>
    private IHost BuildWorker(string database, ScheduleClock clock, FakeFeedTransport feed, string marker)
    {
        var contentRoot = Directory.CreateDirectory(Path.Combine(_root, "content")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(contentRoot, "appsettings.json"));
        var builder = WorkerHost.CreateBuilder(["--contentRoot", contentRoot, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            [TelemetryTestSettings.LlmEmbeddingModel] = "synthetic/embed-pinned",
            [PrivateDataGuard.EnabledSetting] = "true",
            ["Pipeline:TimeZone"] = "UTC",
            ["Pipeline:RunAt"] = "06:00:00",
        }));
        builder.Services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        builder.Services.AddSingleton<TimeProvider>(clock);
        var production = builder.Services.Single(d => d.ServiceType == typeof(IOfferSourceFactory) && d.ImplementationType == typeof(RssOfferSourceFactory));
        builder.Services.Remove(production);
        builder.Services.AddSingleton<IOfferSourceFactory>(new RssOfferSourceFactory(feed.FetchAsync));
        builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, new ScriptedChatClient().On(marker, ScriptedAnswer.Reply(ExtractionAnswer(marker))));
        builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, new ScriptedChatClient().On(marker, ScriptedAnswer.Reply(RankingAnswer())));
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ScriptedEmbeddingGenerator());
        builder.Logging.ClearProviders();
        return builder.Build();
    }

    private static WebApplicationFactory<ApiProgram> CreateApi(string database, FakeGoogle google) =>
        new WebApplicationFactory<ApiProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", database);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = database;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(google.AttachTo);
        });

    private static string ExtractionAnswer(string marker) => new JsonObject
    {
        ["title"] = "Synthetic Engineer",
        ["company"] = "Fictional Company",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = new JsonArray(),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray("Invented City"),
        ["requiredSkills"] = new JsonArray("C#"),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = $"https://jobs.example.test/offers/{marker}",
    }.ToJsonString();

    private static string RankingAnswer() => new JsonObject
    {
        ["score"] = 70,
        ["reason"] = "Synthetic fit.",
        ["gaps"] = new JsonArray(),
    }.ToJsonString();

    private static async Task<IReadOnlyList<OfferSource>> SourcesAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await new OfferSourceStore(context).ListAsync(CancellationToken.None);
    }

    private static async Task<OfferSource> FindAsync(string database, long id)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return Assert.IsType<OfferSource>(await new OfferSourceStore(context).FindAsync(id, CancellationToken.None));
    }

    private static async Task<int> RawOfferCountAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.RawOffers.CountAsync();
    }

    private static string SourceRow(string page, string name) =>
        Assert.Single(SourceRows().Matches(page), m => m.Value.Contains($">{name}</h3>", StringComparison.Ordinal)).Value;

    private static string FormToken(string page, string action)
    {
        var form = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == action);
        var field = AntiforgeryField().Match(form.Groups["body"].Value);
        Assert.True(field.Success, "No antiforgery field in the form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    [GeneratedRegex("<li[^>]*>.*?</li>", RegexOptions.Singleline)]
    private static partial Regex SourceRows();

    [GeneratedRegex("<form[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex Forms();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    /// <summary>Serves <paramref name="body"/> at <paramref name="url"/> only; records every request and refuses any other URL.</summary>
    private sealed class FakeFeedTransport(string url, string body)
    {
        private readonly ConcurrentQueue<Uri> _requests = new();
        private readonly ConcurrentQueue<Uri> _rejected = new();

        public IReadOnlyList<Uri> Requests => _requests.ToArray();

        public IReadOnlyList<Uri> Rejected => _rejected.ToArray();

        public Task<string> FetchAsync(OfferSourceSettings settings, Uri uri, CancellationToken cancellationToken)
        {
            _requests.Enqueue(uri);
            if (uri != new Uri(url))
            {
                _rejected.Enqueue(uri);
                throw new HttpRequestException("unexpected feed URL");
            }

            return Task.FromResult(body);
        }
    }

    /// <summary>A fake clock one minute before the 06:00 UTC run; <see cref="Ready"/> completes when the scheduler waits for it.</summary>
    private sealed class ScheduleClock : FakeTimeProvider
    {
        public ScheduleClock() : base(new DateTimeOffset(2027, 6, 1, 5, 59, 0, TimeSpan.Zero)) { }

        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            // The scheduler's one-shot delay until RunAt; the heartbeat's periodic timer has the same due time.
            if (dueTime == TimeSpan.FromMinutes(1) && period == Timeout.InfiniteTimeSpan)
            {
                Ready.TrySetResult();
            }

            return timer;
        }
    }
}
