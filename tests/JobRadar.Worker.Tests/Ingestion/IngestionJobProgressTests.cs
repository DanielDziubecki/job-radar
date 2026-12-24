using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// #369: a managed source's run writes live progress to its offer_sources row (stage, pages and offers scanned,
/// progress time), throttled on the job's clock, plus one write per stage change, and ends with no active stage.
/// Real Postgres, a fake clock and synthetic boards whose fetcher reads the row before answering each page.
/// </summary>
public sealed class IngestionJobProgressTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)";
    private const string DisplayCanary = "Display name canary";
    private const string FilterCanary = "filter-canary-text";
    private const string UrlCanary = "canary-host.example.test";
    private const string TitleCanary = "Offer title canary";
    private const string ContentCanary = "offer-content-canary";

    private static readonly DateTimeOffset Start = new(2027, 6, 1, 7, 0, 0, TimeSpan.Zero);

    // ---- AC1: progress grows while a multi-page source is read ---------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhileAMultiPageSourceIsReadTheStageIsListingTheCountsGrowAndTheProgressTimeMovesForward()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        var source = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 4));
        var seen = new List<OfferSource>();
        var board = new GenericBoardOfferSourceFactory(async (_, uri, _) =>
        {
            seen.Add(await FindAsync(database, source.Id));
            time.Advance(TimeSpan.FromSeconds(6));
            var page = PageNumber(uri);
            return Listing($"p{page}a", $"p{page}b");
        });
        await using var services = Build(database, time, logs, [board]);

        await services.GetRequiredService<IIngestionJob>().RunAsync(includeManagedSources: true, CancellationToken.None);

        Assert.Equal(4, seen.Count);
        Assert.All(seen, row => Assert.Equal(OfferSource.RunStageListing, row.RunStage));
        Assert.Equal(seen.Select(r => r.PagesScanned!.Value).Order(), seen.Select(r => r.PagesScanned!.Value));
        Assert.Equal(seen.Select(r => r.OffersScanned!.Value).Order(), seen.Select(r => r.OffersScanned!.Value));
        Assert.True(seen[^1].PagesScanned > seen[0].PagesScanned, "pages scanned never grew");
        Assert.True(seen[^1].OffersScanned > seen[0].OffersScanned, "offers scanned never grew");
        Assert.Equal([Start, Start.AddSeconds(6), Start.AddSeconds(12), Start.AddSeconds(18)], seen.Select(r => r.ProgressUpdatedAt!.Value));
        var final = await FindAsync(database, source.Id);
        Assert.Equal((4, 8), (final.PagesScanned, final.OffersScanned));
        AssertNoCanary(logs);
    }

    // ---- AC2: writes are throttled ---------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProgressWritesOfOneStageComeAtMostOnceEveryFiveSecondsPlusTheStartAndTheFinalWrite()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var source = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 20));
        var times = new List<DateTimeOffset>();
        var board = new GenericBoardOfferSourceFactory(async (_, uri, _) =>
        {
            times.Add((await FindAsync(database, source.Id)).ProgressUpdatedAt!.Value);
            time.Advance(TimeSpan.FromSeconds(1));
            return Listing($"p{PageNumber(uri)}");
        });
        await using var services = Build(database, time, new CollectingLoggerProvider(), [board]);

        await services.GetRequiredService<IIngestionJob>().RunAsync(includeManagedSources: true, CancellationToken.None);

        times.Add((await FindAsync(database, source.Id)).ProgressUpdatedAt!.Value);
        var distinct = times.Distinct().ToList();
        Assert.InRange(distinct.Count, 3, (20 / 5) + 3);
        Assert.Equal(Start, distinct[0]);
        Assert.Equal(Start.AddSeconds(20), distinct[^1]);
        foreach (var (earlier, later) in distinct.Zip(distinct.Skip(1)))
        {
            Assert.True(later - earlier >= TimeSpan.FromSeconds(5), $"two writes {later - earlier} apart");
        }
    }

    // ---- AC3: the offer-pages stage, written at each change -------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABoardShowsOfferPagesWhileAnOfferPageIsReadAndListingWhileAListingPageIsReadEachChangeStoredAtOnce()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        var source = await AddBoardAsync(database, DetailPlan(maxPages: 3));
        var stages = new List<(string Kind, string? Stage)>();
        var board = new GenericBoardOfferSourceFactory(async (_, uri, _) =>
        {
            var row = await FindAsync(database, source.Id);
            if (uri.AbsolutePath.StartsWith("/offers/", StringComparison.Ordinal))
            {
                stages.Add(("page", row.RunStage));
                return JsonSerializer.Serialize(new { description = $"Full {ContentCanary} page" });
            }

            stages.Add(("listing", row.RunStage));
            return PageNumber(uri) switch
            {
                1 => Listing("a1"),
                2 => Listing("a2"),
                _ => Listing(Array.Empty<string>()),
            };
        });
        await using var services = Build(database, time, logs, [board]);

        // The clock never moves: every stage change lands inside the throttle window.
        await services.GetRequiredService<IIngestionJob>().RunAsync(includeManagedSources: true, CancellationToken.None);

        Assert.Equal(
            [
                ("listing", OfferSource.RunStageListing), ("page", OfferSource.RunStageOfferPages),
                ("listing", OfferSource.RunStageListing), ("page", OfferSource.RunStageOfferPages),
                ("listing", OfferSource.RunStageListing),
            ],
            stages);
        var final = await FindAsync(database, source.Id);
        Assert.Equal(3 + 2, final.PagesScanned);
        Assert.Equal(2, final.OffersSaved);
        AssertNoCanary(logs);
    }

    // ---- AC4: a successful scheduled run ends with no active stage and its final counts --------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScheduledRunEndsWithNoActiveStageTheFinalCountsAndOffersSavedAsNewPlusUpdated()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var source = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 2));
        var second = false;
        var board = new GenericBoardOfferSourceFactory((_, uri, _) => Task.FromResult(PageNumber(uri) == 1
            ? second ? Listing(("a1", "changed"), ("a2", "same"), ("a3", "same"), ("a4", "same")) : Listing(("a1", "same"), ("a2", "same"), ("a3", "same"))
            : Listing(Array.Empty<string>())));
        await using var services = Build(database, time, new CollectingLoggerProvider(), [board]);
        var job = services.GetRequiredService<IIngestionJob>();
        await job.RunAsync(includeManagedSources: true, CancellationToken.None);
        second = true;
        time.Advance(TimeSpan.FromMinutes(1));

        var summary = await job.RunAsync(includeManagedSources: true, CancellationToken.None);

        Assert.Equal((1, 1, 2), (summary.Sources[0].New, summary.Sources[0].Updated, summary.Sources[0].Unchanged));
        var row = await FindAsync(database, source.Id);
        Assert.Null(row.RunStage);
        Assert.Equal((2, 4, 2), (row.PagesScanned, row.OffersScanned, row.OffersSaved));
        Assert.Equal((OfferSourceFetchStatus.Succeeded, 4, (string?)null), (row.LastStatus, row.OffersRead, row.FailureReason));
        Assert.Equal(Start.AddMinutes(1), row.LastRunAt);
        Assert.Equal(Start.AddMinutes(1), row.RunStartedAt);
    }

    // ---- AC9: failed and unreadable sources end with no stage and the counts reached --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedFetchAndAnUnreadableBoardEndFailedWithNoActiveStageAndTheCountsReachedBeforeTheFailure()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        var feed = await AddAsync(database, OfferSource.RssKind, readPlan: null);
        var unreadable = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 3));
        Task<string> Fetch(OfferSourceSettings _, Uri uri, CancellationToken __)
        {
            time.Advance(TimeSpan.FromSeconds(6));
            return PageNumber(uri) == 1
                ? Task.FromResult(Listing($"{uri.Host}-1", $"{uri.Host}-2"))
                : throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Timeout);
        }

        var rss = new PlannedFactory(OfferSource.RssKind, new GenericBoardOfferSourceFactory(Fetch), ListingPlan("feed.example.test", maxPages: 3));
        await using var services = Build(database, time, logs, [rss, new GenericBoardOfferSourceFactory(Fetch)]);

        await services.GetRequiredService<IIngestionJob>().RunAsync(includeManagedSources: true, CancellationToken.None);

        var failed = await FindAsync(database, feed.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, SourceFetchFailedException.Reasons.Timeout), (failed.LastStatus, failed.FailureReason));
        Assert.Null(failed.RunStage);
        Assert.Equal((1, 2), (failed.PagesScanned, failed.OffersScanned));
        var board = await FindAsync(database, unreadable.Id);
        Assert.Equal((OfferSourceFetchStatus.Failed, OfferSource.BoardUnreadableReason), (board.LastStatus, board.FailureReason));
        Assert.Null(board.RunStage);
        Assert.Equal((1, 2), (board.PagesScanned, board.OffersScanned));
        AssertNoCanary(logs);
    }

    // ---- AC10: a cancelled run ends with no active stage ------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACancelledScheduledRunLeavesTheSourceWithNoActiveStageAndTheCountsWrittenSoFar()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        var source = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 3));
        using var shutdown = new CancellationTokenSource();
        var board = new GenericBoardOfferSourceFactory(async (_, uri, token) =>
        {
            time.Advance(TimeSpan.FromSeconds(6));
            if (PageNumber(uri) == 2)
            {
                await shutdown.CancelAsync();
                token.ThrowIfCancellationRequested();
            }

            return Listing("a1", "a2");
        });
        await using var services = Build(database, time, logs, [board]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            services.GetRequiredService<IIngestionJob>().RunAsync(includeManagedSources: true, shutdown.Token));

        var row = await FindAsync(database, source.Id);
        Assert.Null(row.RunStage);
        Assert.Equal((1, 1), (row.PagesScanned, row.OffersScanned));
        Assert.Null(row.LastStatus);
        AssertNoCanary(logs);
    }

    // ---- AC11: configured sources and disabled rows write nothing --------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunOfConfiguredSourcesOnlyAndADisabledManagedSourceWriteNoProgress()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var enabled = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 1));
        var disabled = await AddAsync(database, OfferSource.BoardKind, ListingPlan("board.example.test", maxPages: 1), enabled: false);
        var board = new GenericBoardOfferSourceFactory((_, _, _) => Task.FromResult(Listing("a1")));
        var configured = new PlannedFactory("TestFeed", new GenericBoardOfferSourceFactory((_, _, _) => Task.FromResult(Listing("c1"))), ListingPlan("feed.example.test", maxPages: 1));
        await using var services = Build(database, time, new CollectingLoggerProvider(), [board, configured], options =>
            options.Sources["configured"] = new OfferSourceOptions { Enabled = true, Kind = "TestFeed" });
        var job = services.GetRequiredService<IIngestionJob>();

        var summary = await job.RunAsync(CancellationToken.None);
        Assert.Equal(1, Assert.Single(summary.Sources).New);
        AssertNoProgress(await FindAsync(database, enabled.Id));

        await job.RunAsync(includeManagedSources: true, CancellationToken.None);
        AssertNoProgress(await FindAsync(database, disabled.Id));
        Assert.NotNull((await FindAsync(database, enabled.Id)).ProgressUpdatedAt);
    }

    // ---- AC13: a failing progress write never fails the source -------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AProgressWriteThatThrowsLeavesTheSourceStoringItsOffersAndRecordingItsResultAndLogsOnlyTheExceptionType()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(Start);
        var logs = new CollectingLoggerProvider();
        var source = await AddBoardAsync(database, ListingPlan("board.example.test", maxPages: 2));
        var board = new GenericBoardOfferSourceFactory((_, uri, _) =>
        {
            time.Advance(TimeSpan.FromSeconds(6));
            return Task.FromResult(PageNumber(uri) == 1 ? Listing("a1", "a2") : Listing(Array.Empty<string>()));
        });
        await using var services = Build(database, time, logs, [board], interceptor: new FailingProgressInterceptor());

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(includeManagedSources: true, CancellationToken.None);

        Assert.Equal(2, Assert.Single(summary.Sources).New);
        var row = await FindAsync(database, source.Id);
        Assert.Equal((OfferSourceFetchStatus.Succeeded, 2, 2), (row.LastStatus, row.OffersRead, row.OffersSaved));
        await using (var context = PostgresContainerFixture.NewContext(database))
        {
            Assert.Equal(2, await context.RawOffers.CountAsync(r => r.Source == source.ArchiveKey));
        }

        var failures = logs.Entries.Where(e => e.Category == typeof(IngestionJob).FullName && e.Message.Contains("progress not written", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(failures);
        Assert.All(failures, e => Assert.Equal(nameof(InvalidOperationException), e.State.First(p => p.Key == "ExceptionType").Value));
        Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(FailingProgressInterceptor.MessageCanary, text, StringComparison.Ordinal));
        AssertNoCanary(logs);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static void AssertNoProgress(OfferSource row)
    {
        Assert.Null(row.RunStage);
        Assert.Null(row.RunStartedAt);
        Assert.Null(row.ProgressUpdatedAt);
        Assert.Null(row.PagesScanned);
        Assert.Null(row.OffersScanned);
    }

    /// <summary>AC12: no log line carries the source's display name, URL, filter or an offer's title or content.</summary>
    private static void AssertNoCanary(CollectingLoggerProvider logs)
    {
        Assert.NotEmpty(logs.Entries);
        foreach (var canary in new[] { DisplayCanary, FilterCanary, UrlCanary, TitleCanary, ContentCanary })
        {
            Assert.All(logs.Entries.SelectMany(e => e.AllText()), text => Assert.DoesNotContain(canary, text, StringComparison.Ordinal));
        }
    }

    private static int PageNumber(Uri uri) =>
        int.Parse(uri.Query.Split('=')[^1], System.Globalization.CultureInfo.InvariantCulture);

    private static string Listing(params string[] ids) => Listing([.. ids.Select(id => (id, "same"))]);

    private static string Listing(params (string Id, string Body)[] items) => JsonSerializer.Serialize(new
    {
        data = items.Select(i => new { id = i.Id, url = $"https://board.example.test/listing/{i.Id}", title = $"{TitleCanary} {i.Id}", body = $"{ContentCanary} {i.Body}" }),
    });

    private static string ListingPlan(string host, int maxPages) =>
        $$"""{"method":"JsonApi","boardHost":"{{host}}","listingUrlTemplate":"https://{{host}}/api?page={page}","paging":{"start":1,"step":1,"maxPages":{{maxPages}}},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url","titlePath":"$.title","contentPath":"$.body"},"searchOptions":[]}""";

    private static string DetailPlan(int maxPages) =>
        """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":MAX_PAGES},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url","titlePath":"$.title","contentPath":"$.body"},"searchOptions":[],"detail":{"urlTemplate":"https://board.example.test/offers/{id}","content":{"kind":"JsonPath","value":"$.description"}}}""".Replace("MAX_PAGES", maxPages.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static Task<OfferSource> AddBoardAsync(string database, string plan) => AddAsync(database, OfferSource.BoardKind, plan);

    private static async Task<OfferSource> AddAsync(string database, string kind, string? readPlan, bool enabled = true)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await new OfferSourceStore(context).AddAsync(
            $"{DisplayCanary} {kind}", kind, $"https://{UrlCanary}/{kind}", FilterCanary, criteria: null, readPlan, enabled, CancellationToken.None);
    }

    private static async Task<OfferSource> FindAsync(string database, long id)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return Assert.IsType<OfferSource>(await new OfferSourceStore(context).FindAsync(id, CancellationToken.None));
    }

    private static ServiceProvider Build(
        string database, TimeProvider time, CollectingLoggerProvider logs, IReadOnlyList<IOfferSourceFactory> factories,
        Action<IngestionOptions>? configure = null, IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options =>
        {
            options.UseNpgsql(database);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddScoped<IRawOfferStore, RawOfferStore>();
        services.AddScoped<OfferSourceStore>();
        services.AddSingleton(time);
        var options = new IngestionOptions { UserAgent = UserAgent };
        configure?.Invoke(options);
        services.AddSingleton(Options.Create(options));
        foreach (var factory in factories)
        {
            services.AddSingleton(factory);
        }

        services.AddSingleton<OfferSourceRegistry>();
        services.AddSingleton<IIngestionJob, IngestionJob>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>A source of another kind read through the Board adapter with a fixed plan, so its pages are counted.</summary>
    private sealed class PlannedFactory(string kind, IOfferSourceFactory inner, string plan) : IOfferSourceFactory
    {
        public string Kind => kind;

        public IOfferSource Create(OfferSourceSettings settings) => inner.Create(settings with { ReadPlan = plan });
    }

    /// <summary>Fails every write of the progress time (start and progress writes); the fetch result still lands.</summary>
    private sealed class FailingProgressInterceptor : DbCommandInterceptor
    {
        public const string MessageCanary = "progress failure message canary";

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("progress_updated_at", StringComparison.Ordinal)
                ? throw new InvalidOperationException(MessageCanary)
                : ValueTask.FromResult(result);
    }
}
