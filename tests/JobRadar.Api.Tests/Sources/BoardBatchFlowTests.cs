using JobRadar.Api.Sources;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Sources;

/// <summary>Board batches: a pasted address list parsed, then each new address set up and saved in the background (#361).</summary>
[Collection(HostTestsGroup.Name)]
[Trait("Category", "Integration")]
public sealed class BoardBatchFlowTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string SavedAddress = "https://saved.example.test/jobs";
    private const string AAddress = "https://a.example.test/jobs";
    private const string CAddress = "https://c.example.test/jobs";
    private const string FtpLine = "ftp://b.example.test";

    private static readonly string MixedPaste = string.Join('\n',
        "", "   ", $" {AAddress}  ", AAddress, "", FtpLine, SavedAddress, "\r", CAddress, "");

    private static readonly SourceCriteria RemoteOnly = new([new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only")]);

    [Fact]
    public async Task AMixedPasteGivesOneOutcomePerDistinctAddressInPasteOrder()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedBoardAsync(db, SavedAddress);
        var setup = new FakeBoardSetup();
        await using var factory = CreateFactory(db, setup);

        var snapshot = await RunAsync(factory, MixedPaste, BoardBatchFilter.None);

        Assert.Equal(
            [(AAddress, BoardBatchStatus.Added, (string?)null), (FtpLine, BoardBatchStatus.Invalid, "address_not_http"),
                (SavedAddress, BoardBatchStatus.Duplicate, null), (CAddress, BoardBatchStatus.Added, null)],
            snapshot.Addresses.Select(a => (a.Address, a.Status, a.Code)));
        var rows = await RowsAsync(db);
        Assert.Equal(rows.Single(r => r.Url == AAddress).Id, snapshot.Addresses[0].SourceId);
        Assert.Equal(rows.Single(r => r.Url == CAddress).Id, snapshot.Addresses[3].SourceId);
    }

    [Fact]
    public async Task OnlyValidNewAddressesReachTheSetupEachInItsOwnCallWithTheBatchCriteria()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedBoardAsync(db, SavedAddress);
        var filterId = await SeedFilterAsync(db);
        var setup = new FakeBoardSetup();
        await using var factory = CreateFactory(db, setup);

        await RunAsync(factory, MixedPaste, new BoardBatchFilter("remote only", RemoteOnly, filterId));

        Assert.Equal([AAddress, CAddress], setup.Calls.Select(c => c.Address.AbsoluteUri));
        Assert.All(setup.Calls, c => Assert.Equal(RemoteOnly.ToJson(), c.Criteria.ToJson()));
    }

    [Fact]
    public async Task ARefusalOrAThrowIsSetupFailedWithItsCodeAndTheLaterAddressesAreStillSaved()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = address => address.Host switch
            {
                "one.example.test" => BoardSetupOutcome.Refuse(BoardSetupRefusals.NoOffers),
                "two.example.test" => throw new InvalidOperationException("synthetic setup crash"),
                "three.example.test" => BoardSetupOutcome.Refuse(BoardSetupBudget.CostLimitCode),
                _ => null,
            },
        };
        await using var factory = CreateFactory(db, setup);

        var snapshot = await RunAsync(
            factory,
            "https://one.example.test/jobs\nhttps://two.example.test/jobs\nhttps://three.example.test/jobs\nhttps://four.example.test/jobs",
            BoardBatchFilter.None);

        Assert.Equal(
            [(BoardBatchStatus.SetupFailed, (string?)"no_offers"), (BoardBatchStatus.SetupFailed, "setup_failed"),
                (BoardBatchStatus.SetupFailed, "setup_cost_limit"), (BoardBatchStatus.Added, null)],
            snapshot.Addresses.Select(a => (a.Status, a.Code)));
        Assert.Equal(["https://four.example.test/jobs"], (await RowsAsync(db)).Select(r => r.Url));
    }

    [Fact]
    public async Task ARefusedAddressKeepsItsCodeAndTheSetupsPagesAndPlansCounts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = address => address.Host switch
            {
                "one.example.test" => BoardSetupOutcome.Refuse(BoardSetupRefusals.PlanMatchedNothing) with { PagesOpened = 4, PlansTried = 2 },
                _ => BoardSetupOutcome.Refuse(BoardSetupRefusals.NoListingFound) with { PagesOpened = 5 },
            },
        };
        await using var factory = CreateFactory(db, setup);

        var snapshot = await RunAsync(factory, "https://one.example.test/jobs\nhttps://two.example.test/jobs", BoardBatchFilter.None);

        Assert.Equal(
            [("plan_matched_nothing", 4, 2), ("no_listing_found", 5, 0)],
            snapshot.Addresses.Select(a => (a.Code!, a.PagesOpened, a.PlansTried)));
    }

    [Fact]
    public async Task EachAddedAddressIsItsOwnEnabledBoardRowWithItsOwnKeyAndPlanAndTheSharedFilter()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        await using var factory = CreateFactory(db, new FakeBoardSetup());

        var filterCriteria = await FilterCriteriaAsync(db, filterId);

        await RunAsync(factory, $"{AAddress}\n{CAddress}", new BoardBatchFilter("remote only", RemoteOnly, filterId));

        var rows = await RowsAsync(db);
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].ArchiveKey, rows[1].ArchiveKey);
        Assert.Equal(PlanFor("a.example.test"), ReadPlan.FromJson(Assert.IsType<string>(rows.Single(r => r.Url == AAddress).ReadPlan)));
        Assert.Equal(PlanFor("c.example.test"), ReadPlan.FromJson(Assert.IsType<string>(rows.Single(r => r.Url == CAddress).ReadPlan)));
        Assert.All(rows, r =>
        {
            Assert.Equal((OfferSource.BoardKind, true, "remote only", RemoteOnly.ToJson(), (long?)filterId), (r.Kind, r.Enabled, r.Filter, Json(r.Criteria), r.FilterId));
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(filterCriteria), System.Text.Json.Nodes.JsonNode.Parse(r.Criteria!)), $"Row criteria {r.Criteria} differ from the filter's {filterCriteria}");
            Assert.DoesNotContain("boardField", r.Criteria!, StringComparison.Ordinal);
        });
        Assert.Equal(["a.example.test", "c.example.test"], rows.Select(r => r.DisplayName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NoFilterSetsUpWithEmptyCriteriaAndSavesNullFilterCriteriaAndFilterId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var factory = CreateFactory(db, setup);

        await RunAsync(factory, AAddress, BoardBatchFilter.None);

        Assert.Empty(Assert.Single(setup.Calls).Criteria.Criteria);
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal(((string?)null, (string?)null, (long?)null), (row.Filter, row.Criteria, row.FilterId));
    }

    [Fact]
    public async Task ASingleAddressWorksLikeAList()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var filterId = await SeedFilterAsync(db);
        await using var factory = CreateFactory(db, new FakeBoardSetup());

        var snapshot = await RunAsync(factory, $"  {AAddress}  ", new BoardBatchFilter("remote only", RemoteOnly, filterId));

        var outcome = Assert.Single(snapshot.Addresses);
        Assert.Equal(BoardBatchStatus.Added, outcome.Status);
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal((outcome.SourceId, OfferSource.BoardKind, AAddress, true, "remote only", RemoteOnly.ToJson(), (long?)filterId),
            ((long?)row.Id, row.Kind, row.Url, row.Enabled, row.Filter, Json(row.Criteria), row.FilterId));
        Assert.Equal(PlanFor("a.example.test"), ReadPlan.FromJson(Assert.IsType<string>(row.ReadPlan)));
    }

    [Fact]
    public async Task MoreThanTwentyAddressesAreRefusedBeforeAnySetupAndNoBatchIsCreated()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var factory = CreateFactory(db, setup);
        var batches = factory.Services.GetRequiredService<BoardBatches>();

        var start = batches.Start(Addresses(21), BoardBatchFilter.None);

        Assert.Equal(new BoardBatchStart(null, "too_many_addresses"), start);
        await Task.Delay(200);
        Assert.Empty(setup.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task AnAddressSavedByAnotherAddWhileTheBatchRunsIsRecordedAsDuplicateAndNotSavedTwice()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = address =>
            {
                if (address.Host == "a.example.test")
                {
                    SeedBoardAsync(db, CAddress).GetAwaiter().GetResult();
                }

                return null;
            },
        };
        await using var factory = CreateFactory(db, setup);

        var snapshot = await RunAsync(factory, $"{AAddress}\n{CAddress}", BoardBatchFilter.None);

        Assert.Equal([BoardBatchStatus.Added, BoardBatchStatus.Duplicate], snapshot.Addresses.Select(a => a.Status));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Single(await new OfferSourceStore(context).ListAsync(default), r => r.Url == CAddress);
    }

    [Fact]
    public async Task TheBatchLogsCarryNoPastedAddressHostOrDisplayName()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedBoardAsync(db, SavedAddress);
        var logs = new CollectingLoggerProvider();
        var setup = new FakeBoardSetup
        {
            Answer = address => address.Host == "c.example.test" ? throw new InvalidOperationException("synthetic crash") : null,
        };
        await using var factory = CreateFactory(db, setup, logs);

        await RunAsync(factory, MixedPaste + "\nhttps://d.example.test/jobs", BoardBatchFilter.None);

        var batchLogs = logs.Entries.Where(e => e.Category.Contains("BoardBatch", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(batchLogs);
        foreach (var text in logs.Entries.SelectMany(e => e.AllText()))
        {
            Assert.DoesNotContain("example.test", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheApiHostRegistersTheBatchStoreAndTheHostedWorker()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var factory = CreateFactory(db, new FakeBoardSetup());

        Assert.NotNull(factory.Services.GetRequiredService<BoardBatches>());
        Assert.Single(factory.Services.GetServices<IHostedService>().OfType<BoardBatchWorker>());
    }

    [Fact]
    public void TheParserTrimsDropsBlankAndRepeatedLinesAndMarksInvalidOnes()
    {
        var tooLong = "https://long.example.test/" + new string('a', 2001 - "https://long.example.test/".Length);

        var (addresses, refusal) = BoardBatchParser.Parse($"\n  {AAddress} \n{AAddress}\r\n\t\n{FtpLine}\nnot a url\n{tooLong}\n{CAddress}");

        Assert.Null(refusal);
        Assert.Equal(2001, tooLong.Length);
        Assert.Equal(
            [(AAddress, BoardBatchStatus.Pending, (string?)null), (FtpLine, BoardBatchStatus.Invalid, "address_not_http"),
                ("not a url", BoardBatchStatus.Invalid, "address_not_http"), (tooLong, BoardBatchStatus.Invalid, "address_too_long"),
                (CAddress, BoardBatchStatus.Pending, null)],
            addresses.Select(a => (a.Address, a.Status, a.Code)));
    }

    [Fact]
    public void TheParserAcceptsExactlyTwentyAddresses()
    {
        var (addresses, refusal) = BoardBatchParser.Parse(Addresses(20) + "\n" + Addresses(20));

        Assert.Null(refusal);
        Assert.Equal(20, addresses.Count);
    }

    [Fact]
    public void TheParserRefusesTwentyOneAddressesCountingInvalidOnes()
    {
        var (addresses, refusal) = BoardBatchParser.Parse(Addresses(20) + "\nftp://x.example.test");

        Assert.Equal("too_many_addresses", refusal);
        Assert.Empty(addresses);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\r\n\t ")]
    public void TheParserRefusesABlankPaste(string pasted)
    {
        Assert.Equal("no_addresses", BoardBatchParser.Parse(pasted).RefusalCode);
    }

    /// <summary>The criteria string stored on the seeded <c>source_filters</c> row.</summary>
    private static async Task<string> FilterCriteriaAsync(string db, long filterId)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return Assert.IsType<SourceFilterListing>(await new SourceFilterStore(context).FindAsync(filterId, default)).Filter.Criteria;
    }

    private static string Json(string? criteria) => SourceCriteria.FromJson(Assert.IsType<string>(criteria)).ToJson();

    private static string Addresses(int count) =>
        string.Join('\n', Enumerable.Range(1, count).Select(i => $"https://board{i}.example.test/jobs"));

    private static async Task<BoardBatchSnapshot> RunAsync(WebApplicationFactory<Program> factory, string pasted, BoardBatchFilter filter)
    {
        var batches = factory.Services.GetRequiredService<BoardBatches>();
        var start = batches.Start(pasted, filter);
        var id = Assert.IsType<string>(start.Id);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (batches.Find(id) is { Finished: true } snapshot)
            {
                return snapshot;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The board batch did not finish.");
    }

    private static ReadPlan PlanFor(string host) => new(
        ReadMethod.JsonApi, host, $"https://{host}/api/jobs?page={{page}}", new ReadPaging(1, 1, 3),
        new ItemLocators("$.items", "$.id", "$.url", "$.title", null), [], null);

    private static async Task SeedBoardAsync(string db, string url)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        await new OfferSourceStore(context).AddAsync(
            "Fictional stored board", OfferSource.BoardKind, url, null, null, PlanFor(new Uri(url).Host).ToJson(), true, default);
    }

    private static async Task<long> SeedFilterAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return (await new SourceFilterStore(context).AddAsync("Remote", "remote only", RemoteOnly.ToJson(), default)).Id;
    }

    private static async Task<IReadOnlyList<OfferSource>> RowsAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return (await new OfferSourceStore(context).ListAsync(default)).Where(r => r.DisplayName != "Fictional stored board").ToList();
    }

    private static WebApplicationFactory<Program> CreateFactory(string db, FakeBoardSetup setup, CollectingLoggerProvider? logs = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", db);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = db;
            settings[TelemetryTestSettings.OtlpEndpoint] = string.Empty;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Information);
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            });
            builder.ConfigureTestServices(services => services.AddSingleton<IBoardSetupService>(setup));
        });

    /// <summary>A fake setup: records each call and verifies a plan for the address's host unless <see cref="Answer"/> says otherwise.</summary>
    private sealed class FakeBoardSetup : IBoardSetupService
    {
        private readonly List<(Uri Address, SourceCriteria Criteria)> _calls = [];

        public Func<Uri, BoardSetupOutcome?>? Answer { get; init; }

        public IReadOnlyList<(Uri Address, SourceCriteria Criteria)> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls];
                }
            }
        }

        public Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            lock (_calls)
            {
                _calls.Add((address, criteria));
            }

            var outcome = Answer?.Invoke(address) ?? new BoardSetupOutcome(null, [], new BoardTestReadResult(
                BoardTestReadStatus.Read, PlanFor(address.Host), [], [], [], [], 0m));
            return Task.FromResult(outcome);
        }
    }
}
