using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cost;
using JobRadar.Core.Cv;
using JobRadar.Core.Digest;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
using JobRadar.Core.Storage;
using JobRadar.Worker.Tests.Ingestion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// The daily pipeline in the real worker host against a migrated Postgres database, over a temp copy of the synthetic
/// fixture offers and a fictional profile, with scripted extraction, ranking and embedding clients.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class DailyPipelineEndToEndTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string FeedbackUrl = "https://feedback.example.test/digest/feedback";
    private const string EmbeddingModel = "synthetic/embed-pinned";
    private const double ExtractionCostPerCall = 0.001;
    private const double RankingCostPerCall = 0.002;
    private const double EmbeddingCostPerCall = 0.0005;

    private static readonly string[] StageSpans =
        ["pipeline.ingestion", "pipeline.extraction", "pipeline.deduplication", "pipeline.ranking", "pipeline.digest", "pipeline.delivery"];

    // Synthetic signing material, built at run time from parts; never a real one.
    private readonly string _signer = string.Concat(Enumerable.Repeat("synthetic-pipeline-signing-", 2)) + Guid.NewGuid().ToString("N");
    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-pipeline-").FullName;
    private readonly string _profileSentinel = $"profile-sentinel-{Guid.NewGuid():N}";
    private readonly string _offerSentinel = $"offer-sentinel-{Guid.NewGuid():N}";

    private readonly List<IHost> _hosts = [];

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            host.Dispose();
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScheduledRunFetchesOnlyEnabledManagedSourcesUsingTheirStoredSettings()
    {
        var time = NewScheduleClock();
        var rss = new ManagedFactory(OfferSource.RssKind);
        var board = new ManagedFactory(OfferSource.BoardKind);
        var run = await ArrangeManagedAsync(time, rss, board);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var first = await store.AddAsync("First feed", rss.Kind, "https://first.example.test/feed", "backend", true, CancellationToken.None);
        var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work",
            boardField: new BoardField("workplaceType", "remote", coversFully: true))]).ToJson();
        var second = await store.AddAsync("Second feed", board.Kind, "https://second.example.test/feed", "remote", criteria, BoardPlan, true, CancellationToken.None);
        var disabled = await store.AddAsync("Disabled feed", rss.Kind, "https://disabled.example.test/feed", null, false, CancellationToken.None);
        var removed = await store.AddAsync("Removed feed", rss.Kind, "https://removed.example.test/feed", null, true, CancellationToken.None);
        var previous = new OfferSourceFetchResult(time.GetUtcNow(), OfferSourceFetchStatus.Failed, 5, "source_failed");
        await store.RecordFetchResultAsync(disabled.ArchiveKey, previous, CancellationToken.None);
        var archived = await SeedManagedOfferAsync(context, removed.ArchiveKey, "old", "{}", time.GetUtcNow());
        Assert.True(await store.RemoveAsync(removed.Id, CancellationToken.None));

        await RunScheduledAsync(run, time);

        foreach (var (source, factory) in new[] { (first, rss), (second, board) })
        {
            var settings = Assert.Single(factory.Fetches);
            Assert.Equal((source.Kind, source.Url, source.Filter), (settings.Kind, settings.Url, settings.Filter));
            Assert.Equal(("JobRadarScheduledTest/1.0", 10, TimeSpan.FromDays(1)), (settings.UserAgent, settings.RateLimit, settings.Cadence));
        }

        var after = Assert.IsType<OfferSource>(await store.FindAsync(disabled.Id, CancellationToken.None));
        Assert.Equal(previous, new OfferSourceFetchResult(after.LastRunAt.GetValueOrDefault(), after.LastStatus.GetValueOrDefault(), after.OffersRead.GetValueOrDefault(), after.FailureReason));
        Assert.Null(Assert.Single(rss.Fetches).Criteria);
        // The column is jsonb, so the stored text is compared as JSON.
        Assert.True(OfferSource.SameJson(criteria, Assert.Single(board.Fetches).Criteria));
        Assert.Null(await store.FindAsync(removed.Id, CancellationToken.None));
        var untouched = await context.RawOffers.AsNoTracking().SingleAsync(r => r.Source == removed.ArchiveKey);
        Assert.Equal((archived.Id, archived.ExternalId, archived.Payload, archived.FetchedAt, archived.ContentHash),
            (untouched.Id, untouched.ExternalId, untouched.Payload, untouched.FetchedAt, untouched.ContentHash));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScheduledSuccessfulFetchUpsertsUnderArchiveKeyAndRecordsAllValidOffersAtCompletion()
    {
        var time = NewScheduleClock();
        var start = time.GetUtcNow();
        var fresh = ManagedItem("001");
        var changed = ManagedItem("002");
        var unchanged = ManagedItem("003");
        IEnumerable<SourceItem> Fetch(OfferSourceSettings _)
        {
            yield return fresh;
            yield return changed;
            yield return unchanged;
            yield return SourceItem.Failed("malformed", "invalid");
            time.Advance(TimeSpan.FromSeconds(15));
        }

        var run = await ArrangeManagedAsync(time, new ManagedFactory(OfferSource.RssKind, Fetch));
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync("Example feed", OfferSource.RssKind, "https://example.test/feed", null, true, CancellationToken.None);
        await store.RecordFetchResultAsync(source.ArchiveKey, new(start, OfferSourceFetchStatus.Failed, 5, "source_failed"), CancellationToken.None);
        var old = await SeedManagedOfferAsync(context, source.ArchiveKey, "002", "{}", start);
        var same = await SeedManagedOfferAsync(context, source.ArchiveKey, "003", Assert.IsType<SourceOffer>(unchanged.Offer).Payload, start);
        var elsewhere = await SeedManagedOfferAsync(context, "other-archive", "002", "{}", start);

        await RunScheduledAsync(run, time);

        var rows = await context.RawOffers.AsNoTracking().Where(r => r.Source == source.ArchiveKey).OrderBy(r => r.ExternalId).ToListAsync();
        Assert.Equal(["001", "002", "003"], rows.Select(r => r.ExternalId));
        Assert.Equal(Assert.IsType<SourceOffer>(fresh.Offer).Payload, rows[0].Payload);
        Assert.Equal((old.Id, Assert.IsType<SourceOffer>(changed.Offer).Payload, start.AddMinutes(1)), (rows[1].Id, rows[1].Payload, rows[1].FetchedAt));
        Assert.Equal((same.Id, same.Payload, same.FetchedAt, same.ContentHash), (rows[2].Id, rows[2].Payload, rows[2].FetchedAt, rows[2].ContentHash));
        Assert.Equal(elsewhere.Payload, (await context.RawOffers.AsNoTracking().SingleAsync(r => r.Id == elsewhere.Id)).Payload);
        var result = Assert.IsType<OfferSource>(await store.FindAsync(source.Id, CancellationToken.None));
        Assert.Equal(start.AddMinutes(1).AddSeconds(15), result.LastRunAt);
        Assert.Equal(TimeSpan.Zero, result.LastRunAt?.Offset);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, result.LastStatus);
        Assert.Equal(3, result.OffersRead);
        Assert.Null(result.FailureReason);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedPartialFailureKeepsOffersAndAttemptsThePendingSourceButStopsThePipeline(bool hosted)
    {
        var time = NewScheduleClock();
        IEnumerable<SourceItem> Fetch(OfferSourceSettings settings)
        {
            if (settings.Filter == "partial")
            {
                yield return ManagedItem("001");
                yield return ManagedItem("002");
                time.Advance(TimeSpan.FromSeconds(15));
                throw new InvalidOperationException("synthetic adapter failure");
            }

            yield return ManagedItem("003");
        }

        var factory = new ManagedFactory(OfferSource.RssKind, Fetch);
        var run = await ArrangeManagedAsync(time, factory);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var first = await store.AddAsync("First feed", factory.Kind, "https://first.example.test/feed", "partial", true, CancellationToken.None);
        var pending = await store.AddAsync("Pending feed", factory.Kind, "https://pending.example.test/feed", null, true, CancellationToken.None);
        var same = await SeedManagedOfferAsync(context, first.ArchiveKey, "002", Assert.IsType<SourceOffer>(ManagedItem("002").Offer).Payload, time.GetUtcNow());
        var completed = time.GetUtcNow().AddSeconds(hosted ? 75 : 15);

        if (hosted)
        {
            await RunScheduledAsync(run, time);
        }
        else
        {
            var summary = await run.Pipeline.RunAsync(time.GetUtcNow().AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);
            Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ingestion].Status);
            Assert.Equal("SourceFailed", summary[PipelineStage.Ingestion].ErrorType);
            Assert.All(summary.Stages.Skip(1), stage => Assert.Equal(PipelineStageStatus.NotRun, stage.Status));
        }

        Assert.Equal([first.Url, pending.Url], factory.Fetches.Select(s => s.Url));
        var rows = await context.RawOffers.AsNoTracking().Where(r => r.Source == first.ArchiveKey).OrderBy(r => r.ExternalId).ToListAsync();
        Assert.Equal(["001", "002"], rows.Select(r => r.ExternalId));
        Assert.Equal((same.Id, same.FetchedAt), (rows[1].Id, rows[1].FetchedAt));
        Assert.Equal("003", (await context.RawOffers.AsNoTracking().SingleAsync(r => r.Source == pending.ArchiveKey)).ExternalId);
        var failed = Assert.IsType<OfferSource>(await store.FindAsync(first.Id, CancellationToken.None));
        Assert.Equal(completed, failed.LastRunAt);
        Assert.Equal(TimeSpan.Zero, failed.LastRunAt?.Offset);
        Assert.Equal(OfferSourceFetchStatus.Failed, failed.LastStatus);
        Assert.Equal(2, failed.OffersRead);
        Assert.Equal("source_failed", failed.FailureReason);
        var succeeded = Assert.IsType<OfferSource>(await store.FindAsync(pending.Id, CancellationToken.None));
        Assert.Equal(completed, succeeded.LastRunAt);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, succeeded.LastStatus);
        Assert.Equal(1, succeeded.OffersRead);
        Assert.Null(succeeded.FailureReason);
        Assert.Empty(run.Extraction.Calls);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(OfferSource.RssKind)]
    public async Task AScheduledManagedSourceWhoseFetchIsTooLargeRecordsResponseTooLargeAndStopsThePipeline(string kind)
    {
        var time = NewScheduleClock();
        IEnumerable<SourceItem> Fetch(OfferSourceSettings _) =>
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.ResponseTooLarge);

        var factory = new ManagedFactory(kind, Fetch);
        var run = await ArrangeManagedAsync(time, factory);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync("Too large board", kind, "https://large.example.test/", null, true, CancellationToken.None);

        var summary = await run.Pipeline.RunAsync(time.GetUtcNow().AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ingestion].Status);
        Assert.Equal("SourceFailed", summary[PipelineStage.Ingestion].ErrorType);
        Assert.All(summary.Stages.Skip(1), stage => Assert.Equal(PipelineStageStatus.NotRun, stage.Status));
        var row = Assert.IsType<OfferSource>(await store.FindAsync(source.Id, CancellationToken.None));
        Assert.Equal((OfferSourceFetchStatus.Failed, SourceFetchFailedException.Reasons.ResponseTooLarge), (row.LastStatus, row.FailureReason));
        Assert.Empty(run.Extraction.Calls);
    }

    private const string BoardPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""";

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("changed_structure", true, OfferSourceFetchStatus.Failed, 0)]
    [InlineData("http_403_first_read", false, OfferSourceFetchStatus.Failed, 0)]
    [InlineData("response_too_large_first_read", false, OfferSourceFetchStatus.Failed, 0)]
    [InlineData("no_items_array", false, OfferSourceFetchStatus.Failed, 0)]
    [InlineData("all_entries_failed", true, OfferSourceFetchStatus.Failed, 0)]
    [InlineData("empty_first_read", false, OfferSourceFetchStatus.Succeeded, 0)]
    [InlineData("one_offer_and_failed_entries", true, OfferSourceFetchStatus.Succeeded, 1)]
    public async Task AnUnreadableBoardIsRecordedBoardUnreadableWhileTheWorkingSourceIsArchivedAndTheDigestIsPublished(
        string read, bool readOffersBefore, OfferSourceFetchStatus expectedStatus, int expectedOffersRead)
    {
        const string boardName = "Synthetic Board Name Canary";
        const string boardUrl = "https://board.example.test/synthetic-board-url-canary";
        const string error = "synthetic-board-exception-canary";
        IEnumerable<SourceItem> ReadBoard(OfferSourceSettings _)
        {
            switch (read)
            {
                case "http_403_first_read":
                    throw new SourceFetchFailedException("http_status", 403);
                case "response_too_large_first_read":
                    throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.ResponseTooLarge);
                case "no_items_array":
                    throw new InvalidDataException(error);
                case "all_entries_failed":
                    yield return SourceItem.Failed("entry-1", error);
                    yield return SourceItem.Failed("entry-2", error);
                    break;
                case "one_offer_and_failed_entries":
                    yield return SourceItem.Failed("entry-1", error);
                    yield return ManagedItem("002");
                    break;
                default:
                    yield break;
            }
        }

        var board = new ManagedFactory(OfferSource.BoardKind, ReadBoard);
        var rss = new ManagedFactory(OfferSource.RssKind, _ => [ManagedItem("001"), ManagedItem("003")]);
        var run = await ArrangeAsync(sourceEnabled: false, sourceFactories: [board, rss],
            lastSettings: new() { ["Ingestion:UserAgent"] = "JobRadarScheduledTest/1.0" });
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var boardRow = await store.AddAsync(boardName, OfferSource.BoardKind, boardUrl, null, null, BoardPlan, true, CancellationToken.None);
        var working = await store.AddAsync("Working feed", OfferSource.RssKind, "https://working.example.test/feed", null, true, CancellationToken.None);
        if (readOffersBefore)
        {
            // An earlier run archived and extracted this offer, so it is not due again in this run.
            var earlier = await SeedManagedOfferAsync(context, boardRow.ArchiveKey, "b-old", "{\"content\":\"synthetic-b-old\"}", DateTimeOffset.UtcNow.AddDays(-1));
            context.OfferExtractions.Add(new OfferExtraction(earlier.Id, earlier.ContentHash, ExtractionStatus.Failed, 2, "invalid_output", null, DateTimeOffset.UtcNow.AddDays(-1)));
            await context.SaveChangesAsync();
        }

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ingestion].Status);
        Assert.All(summary.Stages.Take(5), stage => Assert.Equal(PipelineStageStatus.Succeeded, stage.Status));
        Assert.IsType<long>(summary.DigestId);
        var archived = await context.RawOffers.AsNoTracking().Where(r => r.Source == working.ArchiveKey).OrderBy(r => r.ExternalId).Select(r => r.ExternalId).ToListAsync();
        Assert.Equal(["001", "003"], archived);
        var workingResult = Assert.IsType<OfferSource>(await store.FindAsync(working.Id, CancellationToken.None));
        Assert.Equal((OfferSourceFetchStatus.Succeeded, 2, (string?)null), (workingResult.LastStatus, workingResult.OffersRead, workingResult.FailureReason));
        var boardResult = Assert.IsType<OfferSource>(await store.FindAsync(boardRow.Id, CancellationToken.None));
        var expectedReason = expectedStatus == OfferSourceFetchStatus.Failed ? OfferSource.BoardUnreadableReason : null;
        Assert.Equal((expectedStatus, expectedOffersRead, expectedReason), (boardResult.LastStatus, boardResult.OffersRead, boardResult.FailureReason));

        // Only the working source's offers (and a board offer read in this run) reach the extraction model.
        Assert.NotEmpty(run.Extraction.CallsFor("synthetic-001"));
        Assert.Empty(run.Extraction.CallsFor("synthetic-b-old"));
        Assert.DoesNotContain(run.Extraction.Calls, c => c.Messages.Any(m => m.Text.Contains(error, StringComparison.Ordinal)));
        var logs = run.Logs.Entries.Where(entry => entry.Category == typeof(IngestionJob).FullName || entry.Category == typeof(DailyPipeline).FullName).ToList();
        if (expectedStatus == OfferSourceFetchStatus.Failed)
        {
            Assert.Contains(logs, entry => entry.State.Any(p => p.Key == "Source" && Equals(p.Value, "managed-1"))
                && entry.State.Any(p => p.Key == "Reason" && Equals(p.Value, OfferSource.BoardUnreadableReason)));
        }

        Assert.All(logs, entry => Assert.Null(entry.Exception));
        foreach (var marker in new[] { boardName, "board.example.test", "synthetic-board-url-canary", error, boardRow.ArchiveKey, "http_status" })
        {
            Assert.All(logs.SelectMany(entry => entry.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- #365 AC2 / AC3: legacy JustJoinIt and NoFluffJobs rows are never read and stay untouched -------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScheduledRunReadsOnlyTheBoardRowLeavesLegacyRowsAndTheirArchivedOffersUntouchedAndPublishesTheDigest()
    {
        var justJoinIt = new ManagedFactory(OfferSource.JustJoinItKind, _ => [ManagedItem("j01")]);
        var noFluffJobs = new ManagedFactory(OfferSource.NoFluffJobsKind, _ => [ManagedItem("n01")]);
        var board = new ManagedFactory(OfferSource.BoardKind, _ => [ManagedItem("001")]);
        var run = await ArrangeAsync(sourceEnabled: false, sourceFactories: [justJoinIt, noFluffJobs, board],
            lastSettings: new() { ["Ingestion:UserAgent"] = "JobRadarScheduledTest/1.0" });
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Contract, "A B2B contract")]).ToJson();
        var legacyJustJoinIt = await store.AddAsync("Legacy JustJoinIt", OfferSource.JustJoinItKind, "https://justjoin.example.test/", "backend", criteria, true, CancellationToken.None);
        var legacyNoFluffJobs = await store.AddAsync("Legacy NoFluffJobs", OfferSource.NoFluffJobsKind, "https://nofluff.example.test/", "remote", criteria, true, CancellationToken.None);
        var boardRow = await store.AddAsync("Board", OfferSource.BoardKind, "https://board.example.test/", null, null, BoardPlan, true, CancellationToken.None);
        var earlier = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var previous = new Dictionary<string, OfferSourceFetchResult>
        {
            [legacyJustJoinIt.ArchiveKey] = new(earlier, OfferSourceFetchStatus.Succeeded, 7, null),
            [legacyNoFluffJobs.ArchiveKey] = new(earlier, OfferSourceFetchStatus.Failed, 2, "source_failed"),
            [boardRow.ArchiveKey] = new(earlier, OfferSourceFetchStatus.Succeeded, 1, null),
        };
        foreach (var (key, result) in previous)
        {
            await store.RecordFetchResultAsync(key, result, CancellationToken.None);
        }

        var archived = new[]
        {
            await SeedManagedOfferAsync(context, legacyJustJoinIt.ArchiveKey, "j-old", "{\"content\":\"synthetic-j-old\"}", earlier),
            await SeedManagedOfferAsync(context, legacyNoFluffJobs.ArchiveKey, "n-old", "{\"content\":\"synthetic-n-old\"}", earlier),
        };
        // An earlier run extracted them, so they are not due again in this run.
        foreach (var raw in archived)
        {
            context.OfferExtractions.Add(new OfferExtraction(raw.Id, raw.ContentHash, ExtractionStatus.Failed, 2, "invalid_output", null, earlier));
        }

        await context.SaveChangesAsync();
        var legacyBefore = new List<OfferSource>();
        foreach (var row in new[] { legacyJustJoinIt, legacyNoFluffJobs })
        {
            legacyBefore.Add(Assert.IsType<OfferSource>(await store.FindAsync(row.Id, CancellationToken.None)));
        }

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);

        // AC2: only the Board row is created and fetched; Ingestion succeeds and the digest is published.
        Assert.Empty(justJoinIt.Creates);
        Assert.Empty(justJoinIt.Fetches);
        Assert.Empty(noFluffJobs.Creates);
        Assert.Empty(noFluffJobs.Fetches);
        Assert.Equal("https://board.example.test/", Assert.Single(board.Fetches).Url);
        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ingestion].Status);
        Assert.All(summary.Stages.Take(5), stage => Assert.Equal((stage.Stage, PipelineStageStatus.Succeeded), (stage.Stage, stage.Status)));
        Assert.IsType<long>(summary.DigestId);
        var boardAfter = Assert.IsType<OfferSource>(await store.FindAsync(boardRow.Id, CancellationToken.None));
        Assert.Equal((OfferSourceFetchStatus.Succeeded, 1, (string?)null), (boardAfter.LastStatus.GetValueOrDefault(), boardAfter.OffersRead.GetValueOrDefault(), boardAfter.FailureReason));
        Assert.NotEqual(earlier, boardAfter.LastRunAt);

        // AC3: the legacy rows keep their key, filter, criteria, enabled state and earlier result; their offers stay.
        await using var readBack = PostgresContainerFixture.NewContext(run.Database);
        var readStore = new OfferSourceStore(readBack);
        foreach (var before in legacyBefore)
        {
            var after = Assert.IsType<OfferSource>(await readStore.FindAsync(before.Id, CancellationToken.None));
            Assert.Equal((before.ArchiveKey, before.Filter, before.Enabled), (after.ArchiveKey, after.Filter, after.Enabled));
            Assert.True(OfferSource.SameJson(before.Criteria, after.Criteria));
            Assert.Equal(previous[before.ArchiveKey], new OfferSourceFetchResult(after.LastRunAt.GetValueOrDefault(), after.LastStatus.GetValueOrDefault(), after.OffersRead.GetValueOrDefault(), after.FailureReason));
        }

        foreach (var raw in archived)
        {
            var untouched = await readBack.RawOffers.AsNoTracking().SingleAsync(r => r.Source == raw.Source);
            Assert.Equal((raw.Id, raw.ExternalId, raw.Payload, raw.FetchedAt, raw.ContentHash),
                (untouched.Id, untouched.ExternalId, untouched.Payload, untouched.FetchedAt, untouched.ContentHash));
        }
    }

    // ---- #271 AC8: an offer already in a digest is re-extracted once its page is read, and not listed again ----

    private const string DetailBoardPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url","titlePath":"$.title","contentPath":"$.body"},"searchOptions":[],"detail":{"urlTemplate":"https://board.example.test/offers/{id}","content":{"kind":"JsonPath","value":"$.description"}}}""";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABoardOfferListedWithItsListingContentIsReExtractedAfterItsPageIsReadAndNotListedInADigestAgain()
    {
        var pageAnswers = false;
        var pageRequests = 0;
        Task<string> Fetch(OfferSourceSettings settings, Uri uri, CancellationToken cancellationToken)
        {
            if (uri.AbsoluteUri == "https://board.example.test/api?page=1")
            {
                return Task.FromResult("""{"data":[{"id":"b1","url":"https://example.test/offers/synthetic-001","title":"Synthetic Engineer 001","body":"Listing snippet synthetic-001"}]}""");
            }

            Assert.Equal("https://board.example.test/offers/b1", uri.AbsoluteUri);
            pageRequests++;
            return pageAnswers
                ? Task.FromResult("""{"description":"Full page synthetic-001: B2B 200 PLN/h, C#, Azure"}""")
                : Task.FromException<string>(new SourceFetchFailedException("http_status", 503));
        }

        var run = await ArrangeAsync(sourceEnabled: false, sourceFactories: [new GenericBoardOfferSourceFactory(Fetch)],
            lastSettings: new() { ["Ingestion:UserAgent"] = "JobRadarScheduledTest/1.0" });
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var board = await new OfferSourceStore(context).AddAsync("Synthetic detail board", OfferSource.BoardKind, "https://board.example.test/", null, null, DetailBoardPlan, true, CancellationToken.None);
        var managed = new PipelineRunOptions { IncludeManagedSources = true };

        // Day 1: the page fails; the offer is extracted, ranked and listed with its listing content.
        var day1 = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), managed, CancellationToken.None);
        var raw1 = await context.RawOffers.AsNoTracking().SingleAsync(r => r.Source == board.ArchiveKey);
        Assert.NotNull(raw1.NotFullyReadSince);
        var offer = await context.Offers.AsNoTracking().SingleAsync(o => o.RawOfferId == raw1.Id);
        Assert.Equal([offer.Id], await DigestOfferIdsAsync(run.Database, Assert.IsType<long>(day1.DigestId)));

        // Day 2: the page answers; the row is upgraded, re-extracted, and not listed again.
        pageAnswers = true;
        var day2 = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), managed, CancellationToken.None);

        Assert.Equal(2, pageRequests);
        var raw2 = await context.RawOffers.AsNoTracking().SingleAsync(r => r.Source == board.ArchiveKey);
        Assert.Equal(raw1.Id, raw2.Id);
        Assert.Null(raw2.NotFullyReadSince);
        Assert.NotEqual(raw1.ContentHash, raw2.ContentHash);
        var extraction = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == raw2.Id);
        Assert.Equal(raw2.ContentHash, extraction.ContentHash);
        Assert.NotEmpty(run.Extraction.CallsFor("Full page synthetic-001"));
        Assert.Equal(1, await context.DigestItems.AsNoTracking().CountAsync(i => i.OfferId == offer.Id));
        if (day2.DigestId is long digest2)
        {
            Assert.DoesNotContain(offer.Id, await DigestOfferIdsAsync(run.Database, digest2));
        }
    }

    private static SourceItem ManagedItem(string id) => SourceItem.Fetched(new SourceOffer(id,
        $$"""{"externalId":"{{id}}","url":"https://example.test/offers/{{id}}","content":"Synthetic offer synthetic-{{id}}"}"""));

    private static async Task<RawOffer> SeedManagedOfferAsync(OfferDbContext context, string archive, string id, string payload, DateTimeOffset fetchedAt)
    {
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
        var raw = new RawOffer(archive, id, fetchedAt, payload, hash);
        await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
        return raw;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScheduledManagedFailuresLogOnlyOrdinalsAndFixedReasonsAcrossIngestionAndFetcher()
    {
        var time = NewScheduleClock();
        const string slug = "synthetic-slug-canary";
        const string name = "Synthetic Display Name Canary";
        const string url = "https://synthetic.example.test/synthetic-url-canary";
        const string refusedUrl = "http://127.0.0.1/synthetic-refused-canary";
        const string parser = "synthetic-parser-message-canary";
        const string payload = "synthetic-payload-canary";
        const string error = "synthetic-exception-canary";
        static IEnumerable<SourceItem> Fetch(OfferSourceSettings _)
        {
            yield return ManagedItem("001");
            yield return SourceItem.Failed(slug, parser + " " + payload);
            throw new InvalidOperationException(error);
        }

        var run = await ArrangeManagedAsync(time, new ManagedFactory(OfferSource.BoardKind, Fetch));
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var store = new OfferSourceStore(context);
        var fake = await store.AddAsync(name, OfferSource.BoardKind, url, slug, null, BoardPlan, true, CancellationToken.None);
        // The real fetcher rejects the synthetic loopback URL before connecting.
        var real = await store.AddAsync("Other Display Name Canary", OfferSource.RssKind, refusedUrl, null, true, CancellationToken.None);

        await RunScheduledAsync(run, time);

        var parse = Assert.Single(run.Logs.Entries, entry => entry.Category == typeof(IngestionJob).FullName
            && entry.Level == LogLevel.Warning && entry.State.Any(p => p.Key == "Reason" && Equals(p.Value, "parse_failed")));
        Assert.Equal(2, parse.State.Single(p => p.Key == "Entry").Value);
        var transport = Assert.Single(run.Logs.Entries, entry => entry.Category == typeof(PublicSourceFetcher).FullName && entry.Level == LogLevel.Warning);
        Assert.Equal("managed-2", transport.State.Single(p => p.Key == "Source").Value);
        var logs = run.Logs.Entries.Where(entry => entry.Category == typeof(IngestionJob).FullName || entry.Category == typeof(DailyPipeline).FullName
            || entry.Category == typeof(PublicSourceFetcher).FullName).ToList();
        Assert.Contains(logs, entry => entry.Category == typeof(DailyPipeline).FullName && entry.Level == LogLevel.Error);
        Assert.All(logs, entry => Assert.Null(entry.Exception));
        // The sweep below really sees the progress lines.
        Assert.Contains(logs, entry => entry.Template == "Ingestion source {Source} fetch started"
            && entry.State.Any(p => p.Key == "Source" && Equals(p.Value, "managed-1")));
        Assert.Contains(logs, entry => entry.Template?.StartsWith("Ingestion source {Source} saved:", StringComparison.Ordinal) == true
            && entry.State.Any(p => p.Key == "Source" && Equals(p.Value, "managed-1")));
        Assert.Contains(logs, entry => entry.Template == "Pipeline stage {Stage} started");
        Assert.All(logs.Where(entry => entry.Template is "Ingestion source {Source} fetch started" or "Pipeline stage {Stage} started"
                || entry.Template?.StartsWith("Ingestion source {Source} saved:", StringComparison.Ordinal) == true
                || entry.Template?.StartsWith("Ingestion source {Source} read ", StringComparison.Ordinal) == true),
            entry => Assert.Equal(LogLevel.Information, entry.Level));
        foreach (var marker in new[] { slug, name, "synthetic.example.test", "synthetic-url-canary", "synthetic-refused-canary", parser, payload, error, fake.ArchiveKey, real.ArchiveKey, real.DisplayName })
        {
            Assert.All(logs.SelectMany(entry => entry.AllText()), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AScheduledRunLogsEachStageStartedAndTheSourceProgressInOrderAndClosesWithTheRunDuration()
    {
        var feed = new ManagedFactory(OfferSource.RssKind, _ => [ManagedItem("001"), ManagedItem("003"), SourceItem.Failed("entry-3", "invalid")]);
        var run = await ArrangeAsync(sourceEnabled: false, sourceFactories: [feed],
            lastSettings: new() { ["Ingestion:UserAgent"] = "JobRadarScheduledTest/1.0" });
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        await new OfferSourceStore(context).AddAsync("Progress feed", OfferSource.RssKind, "https://progress.example.test/feed", null, true, CancellationToken.None);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);

        Assert.True(summary.Delivered);
        var logs = run.Logs.Entries
            .Where(e => e.Level == LogLevel.Information && (e.Category == typeof(IngestionJob).FullName || e.Category == typeof(DailyPipeline).FullName))
            .ToList();
        const string started = "Pipeline stage {Stage} started";
        const string succeeded = "Pipeline stage {Stage} succeeded in {DurationMs} ms; cost {CostUsd} USD";
        string? Stage(CapturedLogEntry e) => e.State.FirstOrDefault(p => p.Key == "Stage").Value as string;
        Assert.Equal(
            [
                (started, "ingestion"),
                ("Ingestion source {Source} fetch started", null),
                ("Ingestion source {Source} read {Entries} entries, {Parsed} parsed", null),
                ("Ingestion source {Source} saved: {New} new, {Updated} updated, {Unchanged} unchanged, {Failed} failed in {DurationMs} ms", null),
                (succeeded, "ingestion"),
                (started, "extraction"), (succeeded, "extraction"),
                (started, "deduplication"), (succeeded, "deduplication"),
                (started, "ranking"), (succeeded, "ranking"),
                (started, "digest"), (succeeded, "digest"),
                (started, "delivery"), (succeeded, "delivery"),
            ],
            logs.Where(e => e.Template == started || e.Template == succeeded || e.Category == typeof(IngestionJob).FullName)
                .Select(e => (e.Template, Stage(e))));
        var source = logs.Where(e => e.Category == typeof(IngestionJob).FullName).ToList();
        Assert.All(source, e => Assert.Equal("managed-1", e.State.Single(p => p.Key == "Source").Value));
        Assert.Equal((3, 2), ((int)source[1].State.Single(p => p.Key == "Entries").Value!, (int)source[1].State.Single(p => p.Key == "Parsed").Value!));
        Assert.Equal((2, 0, 0, 1), ((int)source[2].State.Single(p => p.Key == "New").Value!, (int)source[2].State.Single(p => p.Key == "Updated").Value!,
            (int)source[2].State.Single(p => p.Key == "Unchanged").Value!, (int)source[2].State.Single(p => p.Key == "Failed").Value!));
        var pipeline = run.Logs.Entries.Where(e => e.Category == typeof(DailyPipeline).FullName).ToList();
        var outcome = pipeline[^1];
        Assert.Equal("Pipeline run delivered digest {DigestId} on time (deadline {Deadline}) in {DurationMs} ms; total cost {TotalCostUsd} USD", outcome.Template);
        Assert.True((double)outcome.State.Single(p => p.Key == "DurationMs").Value! >= 0);
        Assert.Equal(summary.DigestId, (long?)outcome.State.Single(p => p.Key == "DigestId").Value);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyScheduledStorageSucceedsWithoutInvokingAnyAdapter(bool hosted)
    {
        var time = NewScheduleClock();
        var fixture = new ManagedFactory(FixtureOfferSource.KindName);
        var rss = new ManagedFactory(OfferSource.RssKind);
        var run = await ArrangeManagedAsync(time, fixture, rss);

        if (hosted)
        {
            await RunScheduledAsync(run, time);
            Assert.Contains(run.Logs.Entries, entry => entry.Category == typeof(DailyPipeline).FullName
                && entry.Template == "Pipeline stage {Stage} succeeded in {DurationMs} ms; cost {CostUsd} USD"
                && entry.State.Any(p => p.Key == "Stage" && Equals(p.Value, "ingestion")));
        }
        else
        {
            var summary = await run.Pipeline.RunAsync(time.GetUtcNow().AddHours(1), new PipelineRunOptions { IncludeManagedSources = true }, CancellationToken.None);
            Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ingestion].Status);
            Assert.Equal("off", summary.Fixture);
        }

        Assert.Empty(fixture.Creates);
        Assert.Empty(rss.Creates);
        Assert.Empty(fixture.Fetches);
        Assert.Empty(rss.Fetches);
    }

    private static ScheduleClock NewScheduleClock() => new();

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

    // RunNowService's one-shot 1-minute poll delay would complete ScheduleClock.Ready too; when it is armed before the
    // scheduler's delay until RunAt, the test advances the clock too early and the scheduled run never starts.
    private Task<ArrangedRun> ArrangeManagedAsync(FakeTimeProvider time, params IOfferSourceFactory[] factories) =>
        ArrangeAsync(sourceEnabled: false, time: time, profileFile: ProfileFileKind.None, sourceFactories: factories,
            lastSettings: new() { ["Pipeline:TimeZone"] = "UTC", ["Pipeline:RunAt"] = "06:00:00", ["Ingestion:UserAgent"] = "JobRadarScheduledTest/1.0" },
            configureServices: services =>
            {
                foreach (var runNow in services.Where(d => d.ImplementationType == typeof(global::JobRadar.Worker.Pipeline.RunNowService)).ToList())
                {
                    services.Remove(runNow);
                }
            });

    private static async Task RunScheduledAsync(ArrangedRun run, ScheduleClock time)
    {
        await run.Host.StartAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await time.Ready.Task.WaitAsync(timeout.Token);
            time.Advance(TimeSpan.FromMinutes(1));
            while (!run.Spans.Spans.Any(s => s.Activity.DisplayName == DailyPipeline.RunSpanName))
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            await run.Host.StopAsync();
        }
    }

    private sealed class ManagedFactory(string kind, Func<OfferSourceSettings, IEnumerable<SourceItem>>? read = null) : IOfferSourceFactory
    {
        public string Kind => kind;
        public List<OfferSourceSettings> Creates { get; } = [];
        public List<OfferSourceSettings> Fetches { get; } = [];

        public IOfferSource Create(OfferSourceSettings settings)
        {
            Creates.Add(settings);
            return new ManagedAdapter(settings, Fetches, read);
        }

        private sealed class ManagedAdapter(
            OfferSourceSettings settings, List<OfferSourceSettings> fetches,
            Func<OfferSourceSettings, IEnumerable<SourceItem>>? read) : IOfferSource
        {
            public OfferSourceSettings Settings => settings;

            public IAsyncEnumerable<SourceItem> FetchAsync(CancellationToken cancellationToken)
            {
                fetches.Add(settings);
                return (read?.Invoke(settings) ?? []).ToAsyncEnumerable();
            }
        }
    }

    // ---- AC1: one digest file with the ranked offers ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWritesOneDigestFileListingTheFixtureOffersInScoreOrderWithReasonsGapsAndBothLinks()
    {
        var run = await ArrangeAsync();

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.NotEmpty(run.Embeddings.Calls);
        var digestId = Assert.IsType<long>(summary.DigestId);
        var expectedPath = Path.Combine(run.DeliveryDirectory, $"digest-{digestId}.html");
        Assert.Equal([expectedPath], Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        var offers = HtmlOffers(await File.ReadAllTextAsync(expectedPath));
        Assert.Equal(
            [
                (Title("002"), "Strong fit for retrieval work.", "Missing: LangGraph"),
                (Title("001"), "Good fit for backend work.", "Missing: Python, Rust"),
                (Title("003"), "Same score, later offer.", "Missing: nothing"),
            ],
            offers.Select(o => (o.Title, o.Reason, o.Gaps)));
        var itemIds = await DigestItemIdsAsync(run.Database, digestId);
        Assert.Equal(offers.Count, itemIds.Count);
        for (var i = 0; i < offers.Count; i++)
        {
            Assert.Matches(TokenLink(), offers[i].UpLink);
            Assert.Matches(TokenLink(), offers[i].DownLink);
            Assert.Equal(new DigestLinkClaims(itemIds[i], DigestVote.Up), DigestLinkToken.Verify(Token(offers[i].UpLink), _signer));
            Assert.Equal(new DigestLinkClaims(itemIds[i], DigestVote.Down), DigestLinkToken.Verify(Token(offers[i].DownLink), _signer));
        }

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(Enum.GetValues<PipelineStage>(), summary.Stages.Select(s => s.Stage));
        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        Assert.Equal(expectedPath, summary.DeliveredPath);

        // M1-T11 AC1: no Llm:Limits are configured here, and no offer failed for being over a limit.
        await using var context = JobRadar.Api.Tests.Support.PostgresContainerFixture.NewContext(run.Database);
        Assert.Empty(await context.OfferExtractions.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Empty(await context.OfferScores.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Equal(3, await context.OfferExtractions.CountAsync(e => e.Status == JobRadar.Core.Storage.ExtractionStatus.Succeeded));
        Assert.Equal(3, await context.OfferScores.CountAsync(s => s.Status == JobRadar.Core.Storage.ScoreStatus.Succeeded));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoLimitsConfiguredTheJobsOwnRequestsPassTheRealOpenRouterAdaptersAndGiveTheSameDigest()
    {
        // M1-T11 AC1: the same fixture offers and profile, but every extraction, ranking and embedding request the
        // jobs build goes through the real OpenRouter clients (request policy, limits, max_tokens) to a recording
        // handler that answers as the scripted clients do. No Llm:Limits setting is configured.
        var handler = new RecordingHttpHandler { Respond = OpenRouterAnswer };
        var run = await ArrangeAsync(openRouter: handler);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        var digestId = Assert.IsType<long>(summary.DigestId);
        var offers = HtmlOffers(await File.ReadAllTextAsync(Path.Combine(run.DeliveryDirectory, $"digest-{digestId}.html")));
        Assert.Equal(
            [
                (Title("002"), "Strong fit for retrieval work.", "Missing: LangGraph"),
                (Title("001"), "Good fit for backend work.", "Missing: Python, Rust"),
                (Title("003"), "Same score, later offer.", "Missing: nothing"),
            ],
            offers.Select(o => (o.Title, o.Reason, o.Gaps)));

        var requests = handler.Requests;
        var chat = requests.Where(r => PathOf(r).EndsWith("/chat/completions", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, chat.Count(r => ModelOf(r) == ExtractionModel));
        Assert.Equal(3, chat.Count(r => ModelOf(r) == RankingModel));
        Assert.All(chat, r => Assert.True(Assert.IsAssignableFrom<JsonValue>(Body(r)["max_tokens"]).GetValue<int>() > 0));
        var embedding = Assert.Single(requests, r => PathOf(r).EndsWith("/embeddings", StringComparison.Ordinal));
        Assert.Equal(3, Assert.IsType<JsonArray>(Body(embedding)["input"]).Count);
        Assert.Equal(7, requests.Count(r => !PathOf(r).EndsWith("/models", StringComparison.Ordinal)));

        await using var context = JobRadar.Api.Tests.Support.PostgresContainerFixture.NewContext(run.Database);
        Assert.Empty(await context.OfferExtractions.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Empty(await context.OfferScores.AsNoTracking().Where(e => e.FailureReason == LlmInputTooLargeException.ReasonCode).ToListAsync());
        Assert.Equal(3, await context.OfferExtractions.CountAsync(e => e.Status == JobRadar.Core.Storage.ExtractionStatus.Succeeded));
        Assert.Equal(3, await context.OfferScores.CountAsync(s => s.Status == JobRadar.Core.Storage.ScoreStatus.Succeeded));
    }

    private const string ExtractionModel = "synthetic/extract-pinned";
    private const string RankingModel = "synthetic/rank-pinned";
    private const string ScreeningModel = "synthetic/screen-pinned";
    private static readonly string[] FixtureNumbers = ["001", "002", "003"];

    private static JsonObject Body(RecordedLlmRequest request) => Assert.IsType<JsonObject>(JsonNode.Parse(request.Body));

    private static string PathOf(RecordedLlmRequest request) => Assert.IsType<Uri>(request.Uri).AbsolutePath;

    private static string? ModelOf(RecordedLlmRequest request) => Body(request)["model"]?.GetValue<string>();

    /// <summary>
    /// Answers like the scripted clients: extraction and ranking by the fixture marker in the user message, and one
    /// orthogonal vector per embedding input (so no two fixture offers are similar).
    /// </summary>
    private static HttpResponseMessage OpenRouterAnswer(RecordedLlmRequest request)
    {
        if (PathOf(request).EndsWith("/models", StringComparison.Ordinal))
        {
            // The models list of a step with reasoning off: no model is marked, so no reasoning field is sent.
            return RecordingHttpHandler.Json(HttpStatusCode.OK, """{"data":[]}""");
        }

        var body = Body(request);
        if (PathOf(request).EndsWith("/embeddings", StringComparison.Ordinal))
        {
            var inputs = Assert.IsType<JsonArray>(body["input"]).Count;
            var data = new JsonArray();
            for (var i = 0; i < inputs; i++)
            {
                var vector = new JsonArray();
                for (var d = 0; d < inputs; d++)
                {
                    vector.Add(d == i ? 1f : 0f);
                }

                data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = vector });
            }

            return RecordingHttpHandler.Json(HttpStatusCode.OK, new JsonObject
            {
                ["object"] = "list",
                ["model"] = EmbeddingModel,
                ["data"] = data,
                ["usage"] = new JsonObject { ["prompt_tokens"] = inputs, ["total_tokens"] = inputs, ["cost"] = EmbeddingCostPerCall },
            }.ToJsonString());
        }

        var user = string.Join('\n', Assert.IsType<JsonArray>(body["messages"])
            .Select(m => Assert.IsType<JsonObject>(m))
            .Where(m => m["role"]?.GetValue<string>() == "user")
            .Select(m => Assert.IsAssignableFrom<JsonNode>(m["content"]).ToJsonString()));
        var fixture = FixtureNumbers.Single(f => user.Contains($"synthetic-{f}", StringComparison.Ordinal));
        var (answer, cost) = ModelOf(request) == ExtractionModel
            ? (ExtractionAnswer(fixture), ExtractionCostPerCall)
            : fixture switch
            {
                "001" => (RankingAnswer(70, "Good fit for backend work.", ["Python", "Rust"]), RankingCostPerCall),
                "002" => (RankingAnswer(90, "Strong fit for retrieval work.", ["LangGraph"]), RankingCostPerCall),
                _ => (RankingAnswer(70, "Same score, later offer.", []), RankingCostPerCall),
            };
        var usage = $"{{\"prompt_tokens\":100,\"completion_tokens\":20,\"total_tokens\":120,\"cost\":{cost.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}}}";
        return RecordingHttpHandler.Json(HttpStatusCode.OK, RecordingHttpHandler.ChatJson(answer, usage));
    }

    // ---- AC2: spans per stage with cost, under one run span --------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunHasOnePipelineRunSpanWithAChildSpanPerStageCarryingStageAndCostTags()
    {
        var run = await ArrangeAsync();

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var root = Assert.Single(run.Spans.Spans, s => s.Activity.DisplayName == DailyPipeline.RunSpanName).Activity;
        // The run's profile snapshot is taken at its start (M1-T12), so the file read's profile.load span is a child of the
        // run too; it is not a stage.
        var stages = run.Spans.Spans.Select(s => s.Activity)
            .Where(a => a.ParentSpanId == root.SpanId && a.DisplayName != ProfileServiceCollectionExtensions.LoadSpanName).ToList();
        Assert.Equal(StageSpans, stages.OrderBy(a => a.StartTimeUtc).Select(a => a.DisplayName));
        foreach (var span in stages.Append(root))
        {
            Assert.True(span.IsStopped);
            Assert.Equal(ActivityStatusCode.Unset, span.Status);
        }

        foreach (var span in stages)
        {
            Assert.Equal(span.DisplayName["pipeline.".Length..], span.GetTagItem(DailyPipeline.StageTag));
            Assert.True(span.Duration > TimeSpan.Zero, $"{span.DisplayName} has no duration");
        }

        double Cost(string name) => Assert.IsType<double>(stages.Single(a => a.DisplayName == name).GetTagItem(DailyPipeline.CostTag));
        Assert.Equal(3 * ExtractionCostPerCall, Cost("pipeline.extraction"), 9);
        Assert.Equal(EmbeddingCostPerCall, Cost("pipeline.deduplication"), 9);
        Assert.Equal(3 * RankingCostPerCall, Cost("pipeline.ranking"), 9);
        Assert.Equal((double)summary[PipelineStage.Extraction].CostUsd, Cost("pipeline.extraction"));
        Assert.Equal((double)summary[PipelineStage.Deduplication].CostUsd, Cost("pipeline.deduplication"));
        Assert.Equal((double)summary[PipelineStage.Ranking].CostUsd, Cost("pipeline.ranking"));
        Assert.True(Cost("pipeline.deduplication") > 0);
        Assert.Equal(0d, Cost("pipeline.ingestion"));
        Assert.Equal(0d, Cost("pipeline.digest"));
        Assert.Equal(0d, Cost("pipeline.delivery"));
        var total = Assert.IsType<double>(root.GetTagItem(DailyPipeline.CostTag));
        Assert.Equal((3 * ExtractionCostPerCall) + EmbeddingCostPerCall + (3 * RankingCostPerCall), total, 9);
        Assert.Equal((double)summary.TotalCostUsd, total);
        Assert.Equal(true, root.GetTagItem(DailyPipeline.OnTimeTag));
        Assert.Equal(true, root.GetTagItem(DailyPipeline.CostCompleteTag));
        Assert.True(summary.CostComplete);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADeduplicationStageThatFailsAfterAPaidEmbeddingBatchKeepsTheSubtotalAndMarksTheRunCostIncomplete()
    {
        // 17 offers make two embedding batches of 16 and 1; the first is paid for, the second throws.
        var run = await ArrangeAsync(
            offerCount: 17,
            embeddings: new ScriptedEmbeddingGenerator()
                .WithCostPerCall(EmbeddingCostPerCall)
                .ThrowOnCall(2, new InvalidOperationException("synthetic embedding failure")));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(2, run.Embeddings.Calls.Count);
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Deduplication].Status);
        Assert.False(summary.CostComplete);
        Assert.Equal(17 * (decimal)ExtractionCostPerCall, summary.TotalCostUsd);
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.Equal(false, root.GetTagItem(DailyPipeline.CostCompleteTag));
        Assert.Equal(17 * ExtractionCostPerCall, Assert.IsType<double>(root.GetTagItem(DailyPipeline.CostTag)), 9);
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Error
            && e.Message.Contains("did not deliver", StringComparison.Ordinal)
            && e.State.Any(p => p.Key == "CostComplete" && Equals(p.Value, false)));
    }

    // ---- A stage cancelled by its own token (not the caller's) is a failed stage --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStageCancelledByItsOwnTimeoutIsAFailedStageWithErrorSpansNotAnEscapedCancellation()
    {
        using var timedOut = new CancellationTokenSource();
        await timedOut.CancelAsync();
        var run = await ArrangeAsync(rankingException: new TaskCanceledException("synthetic timeout", null, timedOut.Token));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ranking].Status);
        Assert.Equal(nameof(TaskCanceledException), summary[PipelineStage.Ranking].ErrorType);
        Assert.False(summary.Delivered);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, "pipeline.ranking").Status);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, DailyPipeline.RunSpanName).Status);
        Assert.False(summary.CostComplete);
    }

    // ---- AC3, AC11: a failing ranking stage stops the run before the digest -----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedRankingStageIsLoggedAndMarkedOnItsSpanAndNothingIsComposedOrDelivered()
    {
        const string exceptionType = nameof(InvalidOperationException);
        var run = await ArrangeAsync(throwFromRanking: true);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var ranking = SingleSpan(run, "pipeline.ranking");
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.Equal(ActivityStatusCode.Error, ranking.Status);
        Assert.Equal(ActivityStatusCode.Error, root.Status);
        Assert.Equal(exceptionType, ranking.GetTagItem(DailyPipeline.ErrorTypeTag));
        Assert.DoesNotContain(run.Spans.Spans, s => s.Activity.DisplayName is "pipeline.digest" or "pipeline.delivery");
        var errors = run.Logs.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        Assert.Contains(errors, e => e.Message.Contains("ranking", StringComparison.Ordinal) && e.Message.Contains(exceptionType, StringComparison.Ordinal));
        AssertNoSentinelIn(errors);
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.Equal(0, await DigestRowsAsync(run.Database));
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ranking].Status);
        Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Digest].Status);
        Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Delivery].Status);
        Assert.False(summary.Delivered);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedRunIsNotOnTimeAndItsErrorLogSaysTheDigestWasNotDeliveredNamingTheStage()
    {
        var run = await ArrangeAsync(throwFromRanking: true);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.False(summary.Delivered);
        Assert.False(summary.OnTime);
        Assert.Equal(false, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Error
            && e.Message.Contains("did not deliver", StringComparison.Ordinal)
            && e.Message.Contains("ranking", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Logs.Entries, e => e.Message.Contains("on time", StringComparison.Ordinal) || e.Message.Contains(" late", StringComparison.Ordinal));
    }

    // ---- AC4 / #66 AC2: a missing fixture folder is a skipped source, not a failed run --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASourceWhoseDirectoryIsMissingIsSkippedWithFolderMissingAndTheLaterStagesStillRun()
    {
        var run = await ArrangeAsync(sourceDirectory: Path.Combine(_root, "no-such-directory"));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ingestion].Status);
        Assert.Equal(FixtureOfferSource.FolderMissingReason, summary.Fixture);
        Assert.All(summary.Stages, s => Assert.NotEqual(PipelineStageStatus.Failed, s.Status));
        Assert.All(summary.Stages, s => Assert.NotEqual(PipelineStageStatus.NotRun, s.Status));
        Assert.NotEqual(ActivityStatusCode.Error, SingleSpan(run, "pipeline.ingestion").Status);
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.Equal(0, (await CountsAsync(run.Database)).Offers);
    }

    // ---- AC5: a blank delivery directory starts the host and fails delivery ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABlankDeliveryDirectoryStartsTheHostAndFailsTheDeliveryStageNamingTheSettingAndTheDigest()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var run = await ArrangeAsync(deliveryDirectory: string.Empty, time: time);

        await run.Host.StartAsync();
        PipelineRunSummary summary;
        try
        {
            summary = await run.Pipeline.RunAsync(time.GetUtcNow().AddHours(1), CancellationToken.None);
        }
        finally
        {
            await run.Host.StopAsync();
        }

        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, "pipeline.delivery").Status);
        Assert.Equal(ActivityStatusCode.Error, SingleSpan(run, DailyPipeline.RunSpanName).Status);
        var digestId = Assert.IsType<long>(summary.DigestId);
        var errors = run.Logs.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        Assert.Contains(errors, e => e.Message.Contains(DigestDeliveryOptions.DirectorySetting, StringComparison.Ordinal)
            && e.State.Any(p => p.Key == "DigestId" && p.Value is long id && id == digestId));
        Assert.DoesNotContain(errors, e => e.AllText().Any(t => t.Contains(_signer, StringComparison.Ordinal)));
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Delivery].Status);
        Assert.False(summary.Delivered);
        Assert.Empty(Directory.GetFiles(_root, "digest-*", SearchOption.AllDirectories));
    }

    // ---- AC6: a quiet day still delivers an empty digest -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoEnabledSourceEveryStageSucceedsAndOneDigestFileSaysNoOfferMatches()
    {
        var run = await ArrangeAsync(sourceEnabled: false);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        var file = Assert.Single(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.Contains("No new offers match your profile today.", await File.ReadAllTextAsync(file), StringComparison.Ordinal);
    }

    // ---- AC10: on time or late against the deadline ---------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunFinishingExactlyAtTheDeadlineIsOnTimeAndLogsItAtInformation()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero));
        var run = await ArrangeAsync(time: time);

        var summary = await run.Pipeline.RunAsync(time.GetUtcNow(), CancellationToken.None);

        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        var onTime = Assert.Single(run.Logs.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("on time", StringComparison.Ordinal));
        Assert.Contains(onTime.State, p => p.Key == "DurationMs" && p.Value is double ms && ms >= 0);
        Assert.Contains(onTime.State, p => p.Key == "Deadline" && Equals(p.Value, time.GetUtcNow()));
        Assert.Equal(true, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADigestDeliveredAtTheDeadlineIsOnTimeEvenWhenLoggingAfterDeliveryPassesTheDeadline()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero));
        var run = await ArrangeAsync(time: time, slowLogger: new ClockAdvancingLoggerProvider(time, "Pipeline stage {Stage} succeeded", "delivery", TimeSpan.FromMinutes(5)));
        var deadline = time.GetUtcNow();

        var summary = await run.Pipeline.RunAsync(deadline, CancellationToken.None);

        Assert.True(time.GetUtcNow() > deadline);
        Assert.True(summary.Delivered);
        Assert.True(summary.OnTime);
        Assert.Equal(true, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunFinishingAfterTheDeadlineStillDeliversButIsLateAndLogsAWarningWithTheDeadline()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero));
        var run = await ArrangeAsync(time: time);
        var deadline = time.GetUtcNow().AddMinutes(-1);

        var summary = await run.Pipeline.RunAsync(deadline, CancellationToken.None);

        Assert.True(summary.Delivered);
        Assert.Single(Directory.GetFiles(run.DeliveryDirectory));
        Assert.False(summary.OnTime);
        var warning = Assert.Single(run.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName);
        Assert.Contains("late", warning.Message, StringComparison.Ordinal);
        Assert.Contains(warning.State, p => p.Key == "Deadline" && Equals(p.Value, deadline));
        Assert.Equal(false, SingleSpan(run, DailyPipeline.RunSpanName).GetTagItem(DailyPipeline.OnTimeTag));
    }

    // ---- #65 AC6: with file delivery off (the default) the digest is published at the commit -------------------

    public static TheoryData<bool, bool> DeliveryOffCases => new()
    {
        { false, true },
        { false, false },
        { true, true },
        { true, false },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(DeliveryOffCases))]
    public async Task WithDeliveryOffTheRunIsPublishedAtTheCommitDeliverySkippedAndOnTimeFollowsOnlyTheCommitInstant(bool directorySet, bool deadlineAfterCommit)
    {
        // Composition starts at T0; the digest rows are written at T0+2m, still inside the uncommitted transaction; the
        // commit completes at T0+5m; post-commit work moves to T0+15m. The late deadline (T0+3m) lies between the
        // pre-commit and committed instants, so a timestamp sampled before the commit would wrongly count as on time.
        var start = new DateTimeOffset(2027, 6, 1, 4, 30, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(start);
        var directory = directorySet ? Directory.CreateDirectory(Path.Combine(_root, "delivery-off")).FullName : string.Empty;
        var run = await ArrangeAsync(
            time: time,
            deliveryDirectory: directory,
            deliveryEnabled: null,
            interceptor: new ClockAdvancingDigestInsertAndCommit(time, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3)),
            slowLogger: new ClockAdvancingLoggerProvider(time, "Digest {DigestId} composed", null, TimeSpan.FromMinutes(10)));
        var deadline = deadlineAfterCommit ? start.AddMinutes(10) : start.AddMinutes(3);

        var summary = await run.Pipeline.RunAsync(deadline, CancellationToken.None);

        Assert.Equal(start.AddMinutes(15), time.GetUtcNow());
        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Ranking].Status);
        Assert.Equal(PipelineStageStatus.Succeeded, summary[PipelineStage.Digest].Status);
        Assert.Equal(PipelineStageStatus.Skipped, summary[PipelineStage.Delivery].Status);
        Assert.Equal(DailyPipeline.DeliveryDisabledReason, summary[PipelineStage.Delivery].SkipReason);
        Assert.IsType<long>(summary.DigestId);
        Assert.False(summary.Delivered);
        Assert.Null(summary.DeliveredPath);
        if (directorySet)
        {
            Assert.Empty(Directory.GetFiles(directory, "*", SearchOption.AllDirectories));
        }

        Assert.Empty(Directory.GetFiles(_root, "digest-*", SearchOption.AllDirectories));
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.NotEqual(ActivityStatusCode.Error, root.Status);
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.Equal(deadlineAfterCommit, summary.OnTime);
        Assert.Equal(deadlineAfterCommit, root.GetTagItem(DailyPipeline.OnTimeTag));
        var warnings = run.Logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName).ToList();
        if (deadlineAfterCommit)
        {
            Assert.Empty(warnings);
            var published = Assert.Single(run.Logs.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("published digest", StringComparison.Ordinal));
            Assert.Contains(published.State, p => p.Key == "DurationMs" && p.Value is double ms && ms >= 0);
        }
        else
        {
            var late = Assert.Single(warnings);
            Assert.Contains("published", late.Message, StringComparison.Ordinal);
            Assert.Contains("late", late.Message, StringComparison.Ordinal);
            Assert.Contains(late.State, p => p.Key == "FinishedAt" && Equals(p.Value, start.AddMinutes(5)));
            Assert.Contains(late.State, p => p.Key == "DurationMs" && p.Value is double ms && ms >= 0);
        }
    }

    // ---- #65 AC8: a local Development host publishes with a saved profile and no file, key, URL or directory ------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALocalDevelopmentHostWithASavedProfileAndNoLinkOrDeliverySettingsPublishesOnTimeWithSnapshots(bool legacySettings)
    {
        var run = await ArrangeAsync(
            environment: "Development",
            railway: new FixedEnvironmentVariables(),
            privateDataEnabled: null,
            savedPreferences: "Fictional preferences: small product teams, remote in the EU.",
            profileFile: ProfileFileKind.None,
            deliveryEnabled: null,
            legacyDigestSettings: legacySettings);
        Assert.Equal(PrivateDataMode.LocalDevelopment, run.Host.Services.GetRequiredService<PrivateDataGuard>().Evaluate().Mode);

        await run.Host.StartAsync();
        PipelineRunSummary summary;
        try
        {
            summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        }
        finally
        {
            await run.Host.StopAsync();
        }

        Assert.All(summary.Stages.Take(5), s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(PipelineStageStatus.Skipped, summary[PipelineStage.Delivery].Status);
        Assert.True(summary.OnTime);
        Assert.False(summary.Delivered);
        var digestId = Assert.IsType<long>(summary.DigestId);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        var titles = await context.DigestItems.AsNoTracking().Where(i => i.DigestId == digestId).OrderBy(i => i.Position).Select(i => i.Title).ToListAsync();
        Assert.Equal([Title("002"), Title("001"), Title("003")], titles);
        Assert.Empty(Directory.GetFiles(_root, "digest-*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.Equal(0, run.FileReads.Reads);
    }

    // ---- #63 AC4: a closed private-data guard skips ranking, composition and delivery ------------------------------

    /// <summary>The closed configurations of #63 AC3 (a), (b), (d) and (e): host environment, Railway markers, flag.</summary>
    public static TheoryData<string, string, string?, string?, PrivateDataLockReason> ClosedGuards => new()
    {
        { "a: no markers outside Development", "Production", null, "true", PrivateDataLockReason.MissingMarkers },
        { "b: Development with a Railway marker", "Development", "staging", "true", PrivateDataLockReason.ConflictingSignals },
        { "d: staging with the flag false", "Production", "staging", "false", PrivateDataLockReason.StagingNotEnabled },
        { "d: staging with the flag missing", "Production", "staging", null, PrivateDataLockReason.StagingNotEnabled },
        { "d: staging with an unparsable flag", "Production", "staging", "yes", PrivateDataLockReason.StagingNotEnabled },
        { "e: production with the flag", "Production", "production", "true", PrivateDataLockReason.Production },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(ClosedGuards))]
    public async Task WithTheGuardClosedIngestionExtractionAndDedupRunWhileRankingDigestAndDeliveryAreSkippedAndNoPrivateRowOrFileChanges(
        string configuration, string environment, string? railwayName, string? flag, PrivateDataLockReason reason)
    {
        var railway = new FixedEnvironmentVariables();
        railway.Set(PrivateDataGuard.EnvironmentNameVariable, railwayName);
        var run = await ArrangeAsync(
            environment: environment, railway: railway, privateDataEnabled: flag,
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", hardFilters: new HardFilterInput(WorkMode: "on-site"));
        await SeedPrivateRowsAsync(run.Database);
        // The fixture source is skipped while the guard is closed, so public raw offers are seeded directly to show
        // extraction and dedup still running.
        await SeedPublicRawOffersAsync(run.Database);
        var before = await PrivateRowsAsync(run.Database);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(
            [PipelineStageStatus.Succeeded, PipelineStageStatus.Succeeded, PipelineStageStatus.Succeeded,
             PipelineStageStatus.Skipped, PipelineStageStatus.Skipped, PipelineStageStatus.Skipped],
            summary.Stages.Select(s => s.Status));
        Assert.Equal(FixtureOfferSource.GuardClosedReason, summary.Fixture);
        Assert.Equal(0, await RawOffersFromAsync(run.Database, "fixture"));
        var counts = await CountsAsync(run.Database);
        Assert.True(counts.Offers >= 4, configuration);
        Assert.Equal(counts.Offers, counts.Grouped);
        Assert.Equal(before, await PrivateRowsAsync(run.Database));
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.False(summary.Delivered);
        Assert.Null(summary.DigestId);
        Assert.Null(summary.DeliveredPath);
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.Equal(reason.ToString(), root.GetTagItem(DailyPipeline.PrivateDataTag));
        Assert.Equal(ActivityStatusCode.Unset, root.Status);
        Assert.DoesNotContain(run.Spans.Spans, s => s.Activity.DisplayName is "pipeline.ranking" or "pipeline.digest" or "pipeline.delivery" or "profile.load");
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level >= LogLevel.Warning && e.Category == typeof(DailyPipeline).FullName);
        Assert.DoesNotContain(run.Logs.Entries, e => e.Message.Contains("did not deliver", StringComparison.Ordinal));
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Information
            && e.Category == typeof(DailyPipeline).FullName
            && e.State.Any(p => p.Key == "PrivateDataReason" && Equals(p.Value, reason.ToString())));
        Assert.Empty(run.Ranking.Calls);
        Assert.Equal(HardFilterRejectionReport.Empty, summary.HardFilterRejections);
    }

    // ---- #63 AC10: the guard is evaluated for every run on one host ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnOneHostAClosedRunAnOpenRunAndAClosedRunFollowTheGuardEachTime()
    {
        var railway = new FixedEnvironmentVariables();
        var run = await ArrangeAsync(railway: railway, privateDataEnabled: "true");
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.Equal(PipelineStageStatus.Skipped, first[PipelineStage.Ranking].Status);
        Assert.Equal(0, (await CountsAsync(run.Database)).Scores);

        railway.Set(PrivateDataGuard.EnvironmentNameVariable, "staging");
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.All(second.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.True(second.Delivered);
        Assert.Single(Directory.GetFiles(run.DeliveryDirectory));
        var item = (await DigestItemIdsAsync(run.Database, Assert.IsType<long>(second.DigestId)))[0];
        await using (var connection = new NpgsqlConnection(run.Database))
        {
            await connection.OpenAsync();
            await using var vote = new NpgsqlCommand("INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (@item, 'Up', now())", connection);
            vote.Parameters.AddWithValue("item", item);
            await vote.ExecuteNonQueryAsync();
        }

        var afterOpen = await PrivateRowsAsync(run.Database);
        var callsAfterOpen = run.Ranking.Calls.Count;

        configuration[PrivateDataGuard.EnabledSetting] = "false";
        var third = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(
            [PipelineStageStatus.Skipped, PipelineStageStatus.Skipped, PipelineStageStatus.Skipped],
            third.Stages.Skip(3).Select(s => s.Status));
        Assert.Equal(PipelineStageStatus.Succeeded, third[PipelineStage.Deduplication].Status);
        Assert.Equal(afterOpen, await PrivateRowsAsync(run.Database));
        Assert.Equal(callsAfterOpen, run.Ranking.Calls.Count);
        Assert.Single(Directory.GetFiles(run.DeliveryDirectory));
        var runs = run.Spans.Spans.Where(s => s.Activity.DisplayName == DailyPipeline.RunSpanName).Select(s => s.Activity).OrderBy(a => a.StartTimeUtc).ToList();
        Assert.Equal(
            [nameof(PrivateDataLockReason.MissingMarkers), null, nameof(PrivateDataLockReason.StagingNotEnabled)],
            runs.Select(a => a.GetTagItem(DailyPipeline.PrivateDataTag) as string));
    }

    // ---- M1-T5 AC7: a DB-only run ranks with the saved preferences, one version throughout ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithASavedProfileAndNoProfileFileEveryRankingRequestCarriesTheSavedTextAndScoresAndDigestShareItsVersion()
    {
        var saved = $"Fictional preferences: small product teams, remote. {_profileSentinel}\r\nSecond line about retrieval work.";
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: saved);
        var version = await SavedVersionAsync(run.Database);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(3, run.Ranking.Calls.Count);
        Assert.All(run.Ranking.Calls, call =>
        {
            Assert.Equal(saved.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", PreferencesSent(call));
            Assert.True(call.ProfileData);
        });
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.Equal(3, scores.Count);
        Assert.All(scores, v => Assert.Equal(version, v));
        Assert.Equal([version], digests);
        var rankingSpans = run.Spans.Spans.Where(s => s.Activity.DisplayName == RankingJob.SpanName).ToList();
        Assert.Equal(3, rankingSpans.Count);
        Assert.All(rankingSpans, s => Assert.Equal(version, s.Activity.GetTagItem(RankingJob.ProfileVersionTag)));
        Assert.Equal(0, run.FileReads.Reads);
    }

    // ---- M1-T5 AC8: a save between runs gives a new version; the old rows stay ---------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SavingDifferentPreferencesBetweenRunsGivesANewVersionThatTheNextRunsScoresAndDigestCarry()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional first preferences: backend teams.");
        var v1 = await SavedVersionAsync(run.Database);
        await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var (firstScores, _) = await VersionsAsync(run.Database);

        var v2 = await SavePreferencesAsync(run.Database, "Fictional second preferences: retrieval teams.");
        // The first run published all three offers, so (M1-T12) only a new offer is scored again.
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.NotEqual(v1, v2);
        Assert.All(second.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.Equal(3, firstScores.Count);
        Assert.Equal(3, scores.Count(v => v == v1));
        Assert.Equal(1, scores.Count(v => v == v2));
        Assert.Single(run.Ranking.CallsFor("synthetic-004"));
        Assert.Equal([v1, v2], digests);
    }

    // ---- M1-T5 AC9: a save during a run doesn't split the run's versions ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASaveCommittedWhileTheFirstRankingCallIsAnsweredLeavesTheWholeRunOnItsStartingVersion()
    {
        string? v2 = null;
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences before the edit.",
            wrapRanking: (database, inner) => new FirstCallHookChatClient(inner, async () =>
                v2 = await SavePreferencesAsync(database, "Fictional preferences saved during the run.")));
        var v1 = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        // The first run published all three offers, so (M1-T12) only a new offer is scored again.
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.NotNull(v2);
        Assert.NotEqual(v1, v2);
        Assert.Equal(v2, await SavedVersionAsync(run.Database));
        Assert.All(first.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(3, firstScores.Count);
        Assert.All(firstScores, v => Assert.Equal(v1, v));
        Assert.Equal([v1], firstDigests);
        Assert.All(second.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.Equal(1, scores.Count(v => v == v2));
        Assert.Equal([v1, v2], digests);
    }

    // ---- M1-T5 AC10: with a saved row, profile.md is never opened ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithASavedProfileAMalformedProfileFileIsOpenedZeroTimesAcrossHostBuildTelemetryAndTheRun()
    {
        await using var otlp = new OtlpTestReceiver();
        var run = await ArrangeAsync(profileFile: ProfileFileKind.Malformed, savedPreferences: "Fictional preferences: data platform teams.", otlp: otlp);
        Assert.Equal(0, run.FileReads.Reads);

        await run.Host.StartAsync();
        PipelineRunSummary summary;
        try
        {
            summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        }
        finally
        {
            await run.Host.StopAsync();
        }

        Assert.Equal(0, run.FileReads.Reads);
        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.True(summary.Delivered);
        var version = await SavedVersionAsync(run.Database);
        Assert.Equal([version], (await VersionsAsync(run.Database)).Digests);
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(span => span.Name == RankingJob.SpanName)), "no ranking span was exported");
        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.ScopeName == typeof(RankingJob).FullName && l.Body.StartsWith("Ranking run:", StringComparison.Ordinal))),
            "the run's ranking log was not exported");
        Assert.Equal(0, run.FileReads.Reads);
    }

    // ---- M1-T5 AC11: no row: the profile.md fallback, versioned by the file's SHA-256 -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoSavedProfileAValidProfileFileIsTheFallbackAndScoresAndDigestShareItsSha256()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.Valid);
        var path = Assert.IsType<string>(run.Host.Services.GetRequiredService<IConfiguration>()[TelemetryTestSettings.ProfilePath]);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path)));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(1, run.FileReads.Reads);
        Assert.All(run.Ranking.Calls, call => Assert.Equal("- Small teams\n", PreferencesSent(call)));
        Assert.All(run.Ranking.Calls, call => Assert.Contains(_profileSentinel, call.Messages[1].Text, StringComparison.Ordinal));
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.Equal(3, scores.Count);
        Assert.All(scores, v => Assert.Equal(sha256, v));
        Assert.Equal([sha256], digests);
    }

    // ---- M1-T5 AC12: neither a row nor a file: the private stages are skipped, the run succeeds ------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoSavedProfileAndNoProfileFileRankingDigestAndDeliveryAreSkippedForNoProfileAndNothingIsWritten()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(
            [PipelineStageStatus.Succeeded, PipelineStageStatus.Succeeded, PipelineStageStatus.Succeeded,
             PipelineStageStatus.Skipped, PipelineStageStatus.Skipped, PipelineStageStatus.Skipped],
            summary.Stages.Select(s => s.Status));
        Assert.All(summary.Stages.Skip(3), s => Assert.Equal(DailyPipeline.NoProfileReason, s.SkipReason));
        Assert.DoesNotContain(summary.Stages, s => s.Status == PipelineStageStatus.Failed);
        Assert.Equal((0L, 0), ((await CountsAsync(run.Database)).Scores, await DigestRowsAsync(run.Database)));
        Assert.False(summary.Delivered);
        Assert.Null(summary.DigestId);
        Assert.Empty(run.Ranking.Calls);
        Assert.Empty(Directory.GetFiles(run.DeliveryDirectory, "*", SearchOption.AllDirectories));
        Assert.DoesNotContain(run.Logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.Contains(run.Logs.Entries, e => e.Level == LogLevel.Information
            && e.Category == typeof(DailyPipeline).FullName
            && e.State.Any(p => p.Key == "SkipReason" && Equals(p.Value, DailyPipeline.NoProfileReason)));
        var root = SingleSpan(run, DailyPipeline.RunSpanName);
        Assert.NotEqual(ActivityStatusCode.Error, root.Status);
        Assert.Equal(DailyPipeline.NoProfileReason, root.GetTagItem(DailyPipeline.SkipReasonTag));
        Assert.Equal(0, run.FileReads.Reads);
    }

    // ---- M1-T5 AC13: a malformed file fails only that run; a saved row then recovers -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMalformedProfileFileFailsOnlyThatRunsRankingAndTheNextRunSucceedsOnceAProfileIsSaved()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.Malformed);
        await run.Host.StartAsync();
        try
        {
            var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

            Assert.Equal(PipelineStageStatus.Failed, first[PipelineStage.Ranking].Status);
            Assert.Equal(nameof(ProfileLoadException), first[PipelineStage.Ranking].ErrorType);
            Assert.Equal(PipelineStageStatus.NotRun, first[PipelineStage.Digest].Status);
            Assert.Equal(PipelineStageStatus.NotRun, first[PipelineStage.Delivery].Status);
            Assert.False(run.Host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);

            var version = await SavePreferencesAsync(run.Database, "Fictional preferences saved after the failure.");
            var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

            Assert.All(second.Stages, s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
            Assert.True(second.Delivered);
            var (scores, digests) = await VersionsAsync(run.Database);
            Assert.All(scores, v => Assert.Equal(version, v));
            Assert.Equal([version], digests);
            Assert.Equal(1, run.FileReads.Reads);
        }
        finally
        {
            await run.Host.StopAsync();
        }
    }

    // ---- M1-T9 AC4: with no hard filters the on-site top offer is scored and in the digest -----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoHardFiltersTheTopScoredOfficeOfferIsSentToRankingAndListedInTheDigest()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences: retrieval teams.");

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Single(run.Ranking.CallsFor("synthetic-002"));
        var office = await OfferIdAsync(run.Database, "002");
        var items = await DigestOfferIdsAsync(run.Database, Assert.IsType<long>(summary.DigestId));
        Assert.Equal(office, items[0]);
        Assert.Equal(0, summary.HardFilterRejections.Count);
        Assert.Empty(summary.HardFilterRejections.OfferIds);
    }

    // ---- M1-T9 AC5: a work-mode filter saved on the same unpublished state removes it ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOnSiteHardFilterSavedBeforeTheRunGivesANewVersionDropsTheOfficeOfferBeforeScoringAndReportsIt()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences: retrieval teams.");
        var before = await SavedVersionAsync(run.Database);
        var after = await SaveHardFiltersAsync(run.Database, new HardFilterInput(WorkMode: "on-site"));

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.NotEqual(before, after);
        Assert.Equal(after, await SavedVersionAsync(run.Database));
        Assert.Empty(run.Ranking.CallsFor("synthetic-002"));
        Assert.Equal(2, run.Ranking.Calls.Count);
        var office = await OfferIdAsync(run.Database, "002");
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        Assert.False(await context.OfferScores.AnyAsync(s => s.OfferId == office && s.ProfileVersion == after));
        Assert.Equal(1, summary.HardFilterRejections.Count);
        Assert.Equal([office], summary.HardFilterRejections.OfferIds);
        var digestId = Assert.IsType<long>(summary.DigestId);
        var digest = await context.Digests.AsNoTracking().SingleAsync(d => d.Id == digestId);
        Assert.Equal(after, digest.ProfileVersion);
        var items = await DigestOfferIdsAsync(run.Database, digestId);
        Assert.Equal(2, items.Count);
        Assert.DoesNotContain(office, items);
    }

    // ---- M1-T9 AC6: free-text preferences filter nothing ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FreeTextPreferencesToAvoidOnSiteWorkStillSendTheOfficeOfferToRankingAndRejectNothing()
    {
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences: avoid on-site work; office-only roles are a poor fit. work-mode: on-site");

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Single(run.Ranking.CallsFor("synthetic-002"));
        Assert.Equal(0, summary.HardFilterRejections.Count);
        Assert.Empty(summary.HardFilterRejections.OfferIds);
    }

    // ---- M1-T9 AC9: a failed ranking stage reports no rejection, even after filtering ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhenRankingThrowsAfterTheHardFilterDroppedTheOfficeOfferTheReportIsEmptyAndNothingIsComposed()
    {
        // Offers are scored in id order (001, 002, 003): 001 is answered and 003 throws, so a call for 002 would have
        // been made in between had the hard filter not dropped it.
        ThrowingForMarkerChatClient? thrower = null;
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            hardFilters: new HardFilterInput(WorkMode: "on-site"),
            wrapRanking: (_, inner) => thrower = new ThrowingForMarkerChatClient(inner, "synthetic-003"));
        Assert.NotNull(thrower);
        Assert.Empty(thrower.FailedCalls);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        // Fixture 002 was a due canonical office offer: extracted, grouped, and never sent.
        await using (var context = PostgresContainerFixture.NewContext(run.Database))
        {
            var office = await context.Offers.AsNoTracking().SingleAsync(o => o.Url == "https://example.test/offers/synthetic-002");
            Assert.Equal("office", office.WorkMode);
            Assert.NotNull(office.DedupGroupId);
        }

        Assert.Empty(run.Ranking.CallsFor("synthetic-002"));
        Assert.Single(run.Ranking.CallsFor("synthetic-001"));
        Assert.Contains("synthetic-003", Assert.Single(thrower.FailedCalls), StringComparison.Ordinal);
        Assert.Equal(PipelineStageStatus.Failed, summary[PipelineStage.Ranking].Status);
        Assert.Equal(nameof(InvalidOperationException), summary[PipelineStage.Ranking].ErrorType);
        Assert.Equal(PipelineStageStatus.NotRun, summary[PipelineStage.Digest].Status);
        Assert.Equal(0, await DigestRowsAsync(run.Database));
        Assert.Null(summary.DigestId);
        Assert.Equal(0, summary.HardFilterRejections.Count);
        Assert.Empty(summary.HardFilterRejections.OfferIds);
    }

    /// <summary>
    /// Passes calls to the scripted client, but throws for a call whose user message holds <paramref name="marker"/>.
    /// Each refused call's user message is recorded in <see cref="FailedCalls"/> before the throw.
    /// </summary>
    private sealed class ThrowingForMarkerChatClient(IChatClient inner, string marker) : DelegatingChatClient(inner)
    {
        private readonly ConcurrentQueue<string> failedCalls = new();

        /// <summary>The user messages of the calls this client refused, in order; empty until it throws.</summary>
        public IReadOnlyCollection<string> FailedCalls => failedCalls.ToArray();

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var received = messages.ToList();
            var userText = string.Join("\n", received.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
            if (!userText.Contains(marker, StringComparison.Ordinal))
            {
                return base.GetResponseAsync(received, options, cancellationToken);
            }

            failedCalls.Enqueue(userText);
            throw new InvalidOperationException("synthetic ranking failure");
        }
    }

    private static async Task<long> OfferIdAsync(string database, string fixture)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var url = $"https://example.test/offers/synthetic-{fixture}";
        return await context.Offers.AsNoTracking().Where(o => o.Url == url).Select(o => o.Id).SingleAsync();
    }

    private static async Task<List<long>> DigestOfferIdsAsync(string database, long digestId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.DigestItems.Where(i => i.DigestId == digestId).OrderBy(i => i.Position).Select(i => i.OfferId).ToListAsync();
    }

    // ---- M1-T12: CV-backed ranking under a cost approval ---------------------------------------------------------

    private const string CvFirstLine = "Fictional CV of Ottoline Fenwick, who builds imaginary retrieval systems.";

    /// <summary>A fictional CV, ASCII only, so its first N bytes are its first N characters.</summary>
    private static string FictionalCv(string marker) =>
        $"{CvFirstLine}\nMarker {marker}.\nTen years of made-up .NET work on invented search products, then more invented work on ranking.\n";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UnderAValidApprovalEveryRankingRequestCarriesTheCappedCvAndScoresAndDigestCarryTheCvBackedVersion()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}") + new string('z', 500);
        const int cap = 64;
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences: retrieval teams.", approvable: true, cv: cv, maxCvTokens: cap);
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        var ownerVersion = await SavedVersionAsync(run.Database);
        var expectedCv = cv[..cap];
        var expectedVersion = ExpectedCvVersion(ownerVersion, expectedCv);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.All(summary.Stages.Take(5), s => Assert.Equal(PipelineStageStatus.Succeeded, s.Status));
        Assert.Equal(3, run.Ranking.Calls.Count);
        Assert.All(run.Ranking.Calls, call =>
        {
            var sent = CvSent(call);
            Assert.Equal(expectedCv, sent);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(sent) <= cap);
            Assert.True(call.ProfileData);
        });
        Assert.NotEqual(ownerVersion, expectedVersion);
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.Equal(3, scores.Count);
        Assert.All(scores, v => Assert.Equal(expectedVersion, v));
        Assert.Equal([expectedVersion], digests);
        Assert.Equal(RankingInputMode.CvBacked, summary.RankingInputMode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UnderAValidApprovalWithNoUploadedCvTheRunIsFallbackOnTheOwnerProfileVersionWithAnEmptyCvSection()
    {
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences: retrieval teams.", approvable: true);
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        var ownerVersion = await SavedVersionAsync(run.Database);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(3, run.Ranking.Calls.Count);
        Assert.All(run.Ranking.Calls, call => Assert.Equal(string.Empty, CvSent(call)));
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.All(scores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], digests);
        Assert.Equal(RankingInputMode.Fallback, summary.RankingInputMode);
    }

    public static TheoryData<string> NoApprovalAtRunStart => new() { "none", "expired", "preset ranking model", "volume changed after approving" };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(NoApprovalAtRunStart))]
    public async Task WithoutAValidApprovalAtRunStartNoRequestCarriesTheCvAndScoresAndDigestCarryTheOwnerProfileVersion(string approval)
    {
        var marker = $"cv-{Guid.NewGuid():N}";
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences: retrieval teams.", approvable: true, cv: FictionalCv(marker));
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        switch (approval)
        {
            case "expired":
                await ApproveAsync(run, DateTimeOffset.UtcNow - CostApproval.Validity - TimeSpan.FromMinutes(1));
                break;
            case "preset ranking model":
                await ApproveAsync(run, DateTimeOffset.UtcNow);
                configuration[TelemetryTestSettings.LlmRankingModel] = "@synthetic-preset";
                break;
            case "volume changed after approving":
                await ApproveAsync(run, DateTimeOffset.UtcNow);
                configuration[CostProjection.Volumes.RankedOffersPerDay] = "11";
                break;
        }

        var ownerVersion = await SavedVersionAsync(run.Database);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(3, run.Ranking.Calls.Count);
        Assert.All(run.Ranking.Calls, call =>
        {
            var user = Assert.Single(call.Messages, m => m.Role == ChatRole.User).Text;
            Assert.DoesNotContain(marker, user, StringComparison.Ordinal);
            Assert.DoesNotContain(CvFirstLine, user, StringComparison.Ordinal);
            Assert.Equal(string.Empty, CvSent(call));
        });
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.Equal(3, scores.Count);
        Assert.All(scores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], digests);
        Assert.Equal(RankingInputMode.Fallback, summary.RankingInputMode);
    }

    // ---- M1-T3 AC17: the prefilter's calls need an approval that covers them ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithThePrefilterOnAnApprovalRecordedWithItOffKeepsTheCvOutUntilAnApprovalCoversThePrefilter()
    {
        var marker = $"cv-{Guid.NewGuid():N}";
        var cv = FictionalCv(marker);
        const string preferences = "Fictional preferences: retrieval teams.";
        // 6 generated offers, PrefilterTopN 2 bound at host build: both runs have more than 2 due.
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: preferences, approvable: true, cv: cv, offerCount: 6,
            embeddings: new ScriptedEmbeddingGenerator(OfferEmbedding.SearchDimensions).WithCostPerCall(EmbeddingCostPerCall),
            lastSettings: new Dictionary<string, string?> { ["Ranking:PrefilterTopN"] = "2" });
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        // Approve with the prefilter off, then turn it on: the bound job prefilters, the approval does not cover it.
        configuration["Ranking:PrefilterTopN"] = "0";
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        configuration["Ranking:PrefilterTopN"] = "2";

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        Assert.DoesNotContain(run.Embeddings.Inputs, i => i.Contains(marker, StringComparison.Ordinal) || i.Contains(CvFirstLine, StringComparison.Ordinal));
        Assert.All(run.Ranking.Calls, call => Assert.Equal(string.Empty, CvSent(call)));
        // The prefilter ran: one marked preferences-only profile embedding, and 4 of the 6 offers cut.
        var profileCall = Assert.Single(run.Embeddings.Calls, c => c.ProfileData);
        var profileInput = Assert.Single(profileCall.Inputs);
        Assert.Contains(preferences, profileInput, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, profileInput, StringComparison.Ordinal);
        await using (var context = PostgresContainerFixture.NewContext(run.Database))
        {
            Assert.Equal(4, await context.OfferScores.CountAsync(s => s.Status == ScoreStatus.Cut));
        }

        var embeddingCallsBefore = run.Embeddings.Calls.Count;
        var rankingCallsBefore = run.Ranking.Calls.Count;
        await ApproveAsync(run, DateTimeOffset.UtcNow);

        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        // The 4 offers the first run cut are due again under the CV-backed version; only they compete, so the
        // prefilter runs again and embeds the new profile version once, with the capped CV and the marker.
        var newCalls = run.Embeddings.Calls.Skip(embeddingCallsBefore).ToList();
        var secondProfileCall = Assert.Single(newCalls);
        Assert.True(secondProfileCall.ProfileData);
        var secondInput = Assert.Single(secondProfileCall.Inputs);
        Assert.Contains(cv, secondInput, StringComparison.Ordinal);
        Assert.Contains(marker, secondInput, StringComparison.Ordinal);
        var sent = run.Ranking.Calls.Skip(rankingCallsBefore).ToList();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, call => Assert.Equal(cv, CvSent(call)));

        // The live configuration turns the prefilter off, but the bound job still prefilters: the approval check
        // must judge the bound value, so the settings no longer match and the run stays fallback without the CV.
        configuration["Ranking:PrefilterTopN"] = "0";
        var rankingCallsBeforeThird = run.Ranking.Calls.Count;
        var embeddingInputsBeforeThird = run.Embeddings.Inputs.Count;

        var third = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(RankingInputMode.Fallback, third.RankingInputMode);
        Assert.All(run.Ranking.Calls.Skip(rankingCallsBeforeThird), call => Assert.Equal(string.Empty, CvSent(call)));
        Assert.DoesNotContain(run.Embeddings.Inputs.Skip(embeddingInputsBeforeThird), i => i.Contains(marker, StringComparison.Ordinal) || i.Contains(CvFirstLine, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnceApprovedAnUnscoredOfferAndOneScoredOnlyUnderTheFallbackAreBothSentAndTheFallbackRowStays()
    {
        // Digest:MaxOffers 3: the low-scored fourth offer is scored under the fallback but not published.
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, maxOffers: 3);
        await AddOfferAsync(run, "004", 10);
        var ownerVersion = await SavedVersionAsync(run.Database);
        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        var fallbackRows = await ScoreRowsAsync(run.Database, ownerVersion);
        Assert.Equal(4, fallbackRows.Count);
        var callsBefore = run.Ranking.Calls.Count;
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        await AddOfferAsync(run, "005", 20);

        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var cvVersion = ExpectedCvVersion(ownerVersion, cv);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        var sent = run.Ranking.Calls.Skip(callsBefore).ToList();
        Assert.Equal(2, sent.Count);
        Assert.Single(sent, c => Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text.Contains("synthetic-004", StringComparison.Ordinal));
        Assert.Single(sent, c => Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text.Contains("synthetic-005", StringComparison.Ordinal));
        Assert.All(sent, c => Assert.Equal(cv, CvSent(c)));
        var cvRows = await ScoreOffersAsync(run.Database, cvVersion);
        Assert.Equal([await OfferIdAsync(run.Database, "004"), await OfferIdAsync(run.Database, "005")], cvRows);
        Assert.Equal(fallbackRows, await ScoreRowsAsync(run.Database, ownerVersion));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARestoredApprovalRanksUnderTheSameCvVersionRescoringOnlyTheOfferScoredUnderTheFallbackMeanwhile()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var run = await ArrangeAsync(profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, maxOffers: 3);
        var ownerVersion = await SavedVersionAsync(run.Database);
        var cvVersion = ExpectedCvVersion(ownerVersion, cv);

        // Run 1, approved: 004 (X) is scored under the CV version but falls below the top 3, so it stays unpublished.
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        await AddOfferAsync(run, "004", 10);
        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
        var x = await OfferIdAsync(run.Database, "004");
        var xRow = await ScoreRowsAsync(run.Database, cvVersion, x);

        // Run 2, no approval: 005 (Y) is scored only under the fallback; three higher offers take the digest.
        await RevokeApprovalsAsync(run.Database);
        await AddOfferAsync(run, "005", 5);
        await AddOfferAsync(run, "006", 80);
        await AddOfferAsync(run, "007", 81);
        await AddOfferAsync(run, "008", 82);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.Equal(RankingInputMode.Fallback, second.RankingInputMode);
        var y = await OfferIdAsync(run.Database, "005");
        Assert.Equal([y], (await ScoreOffersAsync(run.Database, ownerVersion)).Where(id => id == y));
        var callsBefore = run.Ranking.Calls.Count;

        // Run 3, approval restored.
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        var third = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(RankingInputMode.CvBacked, third.RankingInputMode);
        var sent = Assert.Single(run.Ranking.Calls.Skip(callsBefore));
        Assert.Contains("synthetic-005", Assert.Single(sent.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal);
        Assert.Equal(cv, CvSent(sent));
        Assert.Contains(y, await ScoreOffersAsync(run.Database, cvVersion));
        Assert.Equal(xRow, await ScoreRowsAsync(run.Database, cvVersion, x));
        var (_, digests) = await VersionsAsync(run.Database);
        Assert.Equal([cvVersion, ownerVersion, cvVersion], digests);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApprovalExpiryOrCvReplacementDuringARunLeavesThatRunOnItsStartingVersionAndTheNextRunPicksItUp(bool replaceCv)
    {
        var start = DateTimeOffset.UtcNow;
        var time = new FakeTimeProvider(start);
        var cv1 = FictionalCv($"cv1-{Guid.NewGuid():N}");
        var cv2 = FictionalCv($"cv2-{Guid.NewGuid():N}");
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            approvable: true,
            cv: cv1,
            time: time,
            wrapRanking: (database, inner) => new FirstCallHookChatClient(inner, async () =>
            {
                if (replaceCv)
                {
                    await SaveCvAsync(database, cv2);
                }
                else
                {
                    time.Advance(TimeSpan.FromHours(2));
                }
            }));
        // Expires one hour after the run starts; the first ranking call moves the clock two hours on.
        await ApproveAsync(run, start - CostApproval.Validity + TimeSpan.FromHours(1));
        var ownerVersion = await SavedVersionAsync(run.Database);
        var v1 = ExpectedCvVersion(ownerVersion, cv1);

        var first = await run.Pipeline.RunAsync(time.GetUtcNow().AddDays(1), CancellationToken.None);
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        var firstCalls = run.Ranking.Calls.Count;
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(time.GetUtcNow().AddDays(1), CancellationToken.None);

        Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
        Assert.Equal(3, firstCalls);
        Assert.All(run.Ranking.Calls.Take(firstCalls), c => Assert.Equal(cv1, CvSent(c)));
        Assert.Equal(3, firstScores.Count);
        Assert.All(firstScores, v => Assert.Equal(v1, v));
        Assert.Equal([v1], firstDigests);
        var next = Assert.Single(run.Ranking.Calls.Skip(firstCalls));
        var (_, digests) = await VersionsAsync(run.Database);
        var offer = await OfferIdAsync(run.Database, "004");
        if (replaceCv)
        {
            var v2 = ExpectedCvVersion(ownerVersion, cv2);
            Assert.NotEqual(v1, v2);
            Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
            Assert.Equal(cv2, CvSent(next));
            Assert.Equal([offer], await ScoreOffersAsync(run.Database, v2));
            Assert.Equal([v1, v2], digests);
        }
        else
        {
            Assert.Equal(RankingInputMode.Fallback, second.RankingInputMode);
            Assert.Equal(string.Empty, CvSent(next));
            Assert.DoesNotContain(CvFirstLine, Assert.Single(next.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal);
            Assert.Equal([offer], await ScoreOffersAsync(run.Database, ownerVersion));
            Assert.Equal([v1, ownerVersion], digests);
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApprovalRecordedOrACvReplacedBeforeRankingButAfterTheRunStartedTakesEffectOnlyFromTheNextRun(bool replaceCv)
    {
        var cv1 = FictionalCv($"cv1-{Guid.NewGuid():N}");
        var cv2 = FictionalCv($"cv2-{Guid.NewGuid():N}");
        ArrangedRun? arranged = null;
        var run = arranged = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            approvable: true,
            cv: cv1,
            // The first extraction call is during the run's Extraction stage: after its start, before Ranking.
            wrapExtraction: (database, inner) => new FirstCallHookChatClient(inner, async () =>
            {
                if (replaceCv)
                {
                    await SaveCvAsync(database, cv2);
                }
                else
                {
                    await ApproveAsync(Assert.IsType<ArrangedRun>(arranged), DateTimeOffset.UtcNow);
                }
            }));
        if (replaceCv)
        {
            await ApproveAsync(run, DateTimeOffset.UtcNow);
        }

        var ownerVersion = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, _) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(3, firstCalls.Count);
        var next = Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count));
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(replaceCv ? cv2 : cv1, CvSent(next));
        if (replaceCv)
        {
            var v1 = ExpectedCvVersion(ownerVersion, cv1);
            Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
            Assert.All(firstCalls, c => Assert.Equal(cv1, CvSent(c)));
            Assert.All(firstScores, v => Assert.Equal(v1, v));
            Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, ExpectedCvVersion(ownerVersion, cv2)));
        }
        else
        {
            Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
            Assert.All(firstCalls, c => Assert.Equal(string.Empty, CvSent(c)));
            Assert.All(firstCalls, c => Assert.DoesNotContain(CvFirstLine, Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal));
            Assert.All(firstScores, v => Assert.Equal(ownerVersion, v));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalCommittedBeforeTheRunsStartSnapshotIsFixedIsUsedByThatRun()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        ArrangedRun? arranged = null;
        var reads = 0;
        var run = arranged = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            approvable: true,
            cv: cv,
            // Committed as the run's start reader is called, before it fixes its database snapshot and start instant.
            beforeProfileRead: async () =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    await ApproveAsync(Assert.IsType<ArrangedRun>(arranged), DateTimeOffset.UtcNow);
                }
            });
        var ownerVersion = await SavedVersionAsync(run.Database);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(RankingInputMode.CvBacked, summary.RankingInputMode);
        Assert.Equal(3, run.Ranking.Calls.Count);
        Assert.All(run.Ranking.Calls, c => Assert.Equal(cv, CvSent(c)));
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.All(scores, v => Assert.Equal(ExpectedCvVersion(ownerVersion, cv), v));
        Assert.Equal([ExpectedCvVersion(ownerVersion, cv)], digests);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvReplacementCommittedBetweenTheStartupProfileReadAndTheCvReadTakesEffectOnlyFromTheNextRun()
    {
        var cv1 = FictionalCv($"cv1-{Guid.NewGuid():N}");
        var cv2 = FictionalCv($"cv2-{Guid.NewGuid():N}");
        var hook = new AfterFirstOwnerProfileRead();
        var write = new ConcurrentWrite();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv1, interceptor: hook);
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        // Committed on another connection once the run's startup owner_profile query has returned, before its CV query.
        hook.Then = () => write.StartAsync(run.Database, () => SaveCvAsync(run.Database, cv2));
        var ownerVersion = await SavedVersionAsync(run.Database);
        var v1 = ExpectedCvVersion(ownerVersion, cv1);
        var v2 = ExpectedCvVersion(ownerVersion, cv2);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        await write.Completion;
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(cv1, CvSent(c)));
        Assert.Equal(3, firstScores.Count);
        Assert.All(firstScores, v => Assert.Equal(v1, v));
        Assert.Equal([v1], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv2, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, v2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalTimestampedBeforeTheRunStartedButCommittedAfterItsStartupProfileReadTakesEffectOnlyFromTheNextRun()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var hook = new AfterFirstOwnerProfileRead();
        var write = new ConcurrentWrite();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, interceptor: hook);
        // Its CreatedAt is sampled before the run starts (as cost-project does before saving); the commit comes after the
        // run's startup owner_profile query has returned, before its approval query.
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        hook.Then = () => write.StartAsync(run.Database, () => ApproveAsync(run, createdAt));
        var ownerVersion = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        await write.Completion;
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(string.Empty, CvSent(c)));
        Assert.All(firstCalls, c => Assert.DoesNotContain(CvFirstLine, Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal));
        Assert.All(firstScores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, ExpectedCvVersion(ownerVersion, cv)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvReplacementCommittedAfterTheRunStartedButBeforeItsStartupProfileQueryTakesEffectOnlyFromTheNextRun()
    {
        var cv1 = FictionalCv($"cv1-{Guid.NewGuid():N}");
        var cv2 = FictionalCv($"cv2-{Guid.NewGuid():N}");
        var hook = new BeforeFirstOwnerProfileRead();
        var write = new ConcurrentWrite();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv1, interceptor: hook);
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        // Committed on another connection once the run has started, just before its startup owner_profile query is sent.
        hook.Then = () => write.StartAsync(run.Database, () => SaveCvAsync(run.Database, cv2));
        var ownerVersion = await SavedVersionAsync(run.Database);
        var v1 = ExpectedCvVersion(ownerVersion, cv1);
        var v2 = ExpectedCvVersion(ownerVersion, cv2);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        await write.Completion;
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(cv1, CvSent(c)));
        Assert.Equal(3, firstScores.Count);
        Assert.All(firstScores, v => Assert.Equal(v1, v));
        Assert.Equal([v1], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv2, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, v2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalTimestampedBeforeTheRunStartedButCommittedBeforeItsStartupProfileQueryTakesEffectOnlyFromTheNextRun()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var hook = new BeforeFirstOwnerProfileRead();
        var write = new ConcurrentWrite();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, interceptor: hook);
        // Its CreatedAt is sampled before the run starts (as cost-project does before saving); the commit comes once the run
        // has started, just before its startup owner_profile query is sent.
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        hook.Then = () => write.StartAsync(run.Database, () => ApproveAsync(run, createdAt));
        var ownerVersion = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        await write.Completion;
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(string.Empty, CvSent(c)));
        Assert.All(firstCalls, c => Assert.DoesNotContain(CvFirstLine, Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal));
        Assert.All(firstScores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, ExpectedCvVersion(ownerVersion, cv)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASettingsReloadDuringTheStartupProfileReadToApprovedSettingsTakesEffectOnlyFromTheNextRun()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var hook = new AfterFirstOwnerProfileRead();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, interceptor: hook);
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        var approvedVolume = configuration[CostProjection.Volumes.RankedOffersPerDay];
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        // The run starts on a volume no approval covers; while its startup owner_profile read is answered, the
        // configuration reloads back to the approved volume.
        configuration[CostProjection.Volumes.RankedOffersPerDay] = "11";
        hook.Then = () =>
        {
            configuration[CostProjection.Volumes.RankedOffersPerDay] = approvedVolume;
            return Task.CompletedTask;
        };
        var ownerVersion = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(string.Empty, CvSent(c)));
        Assert.All(firstCalls, c => Assert.DoesNotContain(CvFirstLine, Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal));
        Assert.All(firstScores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, ExpectedCvVersion(ownerVersion, cv)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASettingsReloadToAnUnapprovedVolumeBeforeTheStartupLockIsAcquiredSendsNoCvInThatRun()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var hook = new BeforeStartupLock();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, interceptor: hook);
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        // The run begins on the approved settings; right before its startup lock is requested, the configuration reloads
        // to a ranking volume no approval covers.
        hook.Then = () =>
        {
            configuration[CostProjection.Volumes.RankedOffersPerDay] = "11";
            return Task.CompletedTask;
        };
        var ownerVersion = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        var calls = run.Ranking.Calls.ToList();
        var (scores, digests) = await VersionsAsync(run.Database);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.Equal(string.Empty, CvSent(c)));
        Assert.All(calls, c => Assert.DoesNotContain(CvFirstLine, Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal));
        Assert.Equal(3, scores.Count);
        Assert.All(scores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], digests);
    }

    /// <summary>
    /// Runs <see cref="Then"/> once, right before the host's first <c>LOCK TABLE</c> statement is sent: the run-start
    /// reader's startup lock on the input tables.
    /// </summary>
    private sealed class BeforeStartupLock : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _fired;

        public Func<Task>? Then { get; set; }

        public int Fired => Volatile.Read(ref _fired);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Then is { } then
                && command.CommandText.TrimStart().StartsWith("LOCK TABLE", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await then();
            }

            return result;
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalExpiringWhileTheStartupSnapshotIsFixedStillHoldsForThatRunAndNotForTheNext()
    {
        var start = DateTimeOffset.UtcNow;
        var time = new FakeTimeProvider(start);
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var hook = new AfterFirstSnapshotAnchor();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, time: time, interceptor: hook);
        // Valid when the run starts and expires one minute later; the clock moves two minutes on once the statement that
        // fixes the run's database snapshot has executed, before its result is processed.
        await ApproveAsync(run, start - CostApproval.Validity + TimeSpan.FromMinutes(1));
        hook.Then = () =>
        {
            time.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        };
        var ownerVersion = await SavedVersionAsync(run.Database);
        var cvVersion = ExpectedCvVersion(ownerVersion, cv);

        var first = await run.Pipeline.RunAsync(time.GetUtcNow().AddDays(1), CancellationToken.None);
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(time.GetUtcNow().AddDays(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(cv, CvSent(c)));
        Assert.Equal(3, firstScores.Count);
        Assert.All(firstScores, v => Assert.Equal(cvVersion, v));
        Assert.Equal([cvVersion], firstDigests);
        Assert.Equal(RankingInputMode.Fallback, second.RankingInputMode);
        var next = Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count));
        Assert.Equal(string.Empty, CvSent(next));
        Assert.DoesNotContain(CvFirstLine, Assert.Single(next.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal);
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, ownerVersion));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvReplacementCommittedAfterTheRunStartInstantButBeforeItsSnapshotIsFixedTakesEffectOnlyFromTheNextRun()
    {
        var cv1 = FictionalCv($"cv1-{Guid.NewGuid():N}");
        var cv2 = FictionalCv($"cv2-{Guid.NewGuid():N}");
        var hook = new BeforeFirstSnapshotAnchor();
        var write = new ConcurrentWrite();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv1, interceptor: hook);
        await ApproveAsync(run, DateTimeOffset.UtcNow);
        // Sent on another connection after the run's start instant is sampled, just before the statement that fixes its
        // database snapshot.
        hook.Then = () => write.StartAsync(run.Database, () => SaveCvAsync(run.Database, cv2));
        var ownerVersion = await SavedVersionAsync(run.Database);
        var v1 = ExpectedCvVersion(ownerVersion, cv1);
        var v2 = ExpectedCvVersion(ownerVersion, cv2);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        await write.Completion;
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.CvBacked, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(cv1, CvSent(c)));
        Assert.Equal(3, firstScores.Count);
        Assert.All(firstScores, v => Assert.Equal(v1, v));
        Assert.Equal([v1], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv2, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, v2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalTimestampedBeforeTheRunStartButCommittedAfterItsStartInstantBeforeItsSnapshotIsFixedTakesEffectOnlyFromTheNextRun()
    {
        var cv = FictionalCv($"cv-{Guid.NewGuid():N}");
        var hook = new BeforeFirstSnapshotAnchor();
        var write = new ConcurrentWrite();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: cv, interceptor: hook);
        // Its CreatedAt is sampled before the run starts (as cost-project does before saving); it is sent on another
        // connection after the run's start instant is sampled, just before the statement that fixes its database snapshot.
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        hook.Then = () => write.StartAsync(run.Database, () => ApproveAsync(run, createdAt));
        var ownerVersion = await SavedVersionAsync(run.Database);

        var first = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        await write.Completion;
        var firstCalls = run.Ranking.Calls.ToList();
        var (firstScores, firstDigests) = await VersionsAsync(run.Database);
        await AddOfferAsync(run, "004", 50);
        var second = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(1, hook.Fired);
        Assert.Equal(RankingInputMode.Fallback, first.RankingInputMode);
        Assert.Equal(3, firstCalls.Count);
        Assert.All(firstCalls, c => Assert.Equal(string.Empty, CvSent(c)));
        Assert.All(firstCalls, c => Assert.DoesNotContain(CvFirstLine, Assert.Single(c.Messages, m => m.Role == ChatRole.User).Text, StringComparison.Ordinal));
        Assert.All(firstScores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], firstDigests);
        Assert.Equal(RankingInputMode.CvBacked, second.RankingInputMode);
        Assert.Equal(cv, CvSent(Assert.Single(run.Ranking.Calls.Skip(firstCalls.Count))));
        Assert.Equal([await OfferIdAsync(run.Database, "004")], await ScoreOffersAsync(run.Database, ExpectedCvVersion(ownerVersion, cv)));
    }

    /// <summary>
    /// A write on another connection, started from inside the run's startup: <see cref="StartAsync"/> returns once the
    /// write has committed or is waiting on a lock, so the run goes on without waiting for a write it may be blocking.
    /// </summary>
    private sealed class ConcurrentWrite
    {
        private Task? _write;

        /// <summary>The write; await it after the run.</summary>
        public Task Completion => _write ?? Task.CompletedTask;

        public async Task StartAsync(string database, Func<Task> write)
        {
            _write = Task.Run(write);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!_write.IsCompleted && !await WaitsOnALockAsync(database))
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The concurrent write neither committed nor waited on a lock.");
                }

                await Task.Delay(10);
            }
        }

        private static async Task<bool> WaitsOnALockAsync(string database)
        {
            await using var connection = new NpgsqlConnection(database);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid WHERE NOT l.granted AND a.datname = current_database()";
            return (long)(await command.ExecuteScalarAsync() ?? 0L) > 0;
        }
    }

    /// <summary>
    /// Runs <see cref="Then"/> once, right before the host's first <c>SELECT 1</c> statement is sent: after the run-start
    /// reader has sampled the run's start instant, before the statement that fixes its database snapshot.
    /// </summary>
    private sealed class BeforeFirstSnapshotAnchor : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _fired;

        public Func<Task>? Then { get; set; }

        public int Fired => Volatile.Read(ref _fired);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Then is { } then
                && string.Equals(command.CommandText.Trim(), "SELECT 1", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await then();
            }

            return result;
        }
    }

    /// <summary>
    /// Runs <see cref="Then"/> once, right after the host's first <c>SELECT 1</c> statement has executed: the statement the
    /// run-start reader sends to fix its database snapshot.
    /// </summary>
    private sealed class AfterFirstSnapshotAnchor : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _fired;

        public Func<Task>? Then { get; set; }

        public int Fired => Volatile.Read(ref _fired);

        public override async ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (Then is { } then
                && string.Equals(command.CommandText.Trim(), "SELECT 1", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await then();
            }

            return result;
        }
    }

    /// <summary>
    /// Runs <see cref="Then"/> once, right before the host's first owner_profile query is sent: after the run has started,
    /// before its startup profile read. The hook's own writes go through another connection.
    /// </summary>
    private sealed class BeforeFirstOwnerProfileRead : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _fired;

        public Func<Task>? Then { get; set; }

        public int Fired => Volatile.Read(ref _fired);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Then is { } then
                && command.CommandText.Contains("FROM owner_profile", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await then();
            }

            return result;
        }
    }

    /// <summary>
    /// Runs <see cref="Then"/> once, right after the host's first owner_profile query has returned its rows: the run's
    /// startup read. The hook's own writes go through another connection.
    /// </summary>
    private sealed class AfterFirstOwnerProfileRead : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _fired;

        public Func<Task>? Then { get; set; }

        public int Fired => Volatile.Read(ref _fired);

        public override async ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Then is { } then
                && command.CommandText.Contains("FROM owner_profile", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
            {
                await then();
            }

            return result;
        }
    }

    /// <summary>The real run-start reader with a hook that runs before each read.</summary>
    private sealed class HookedRunStartInputsReader(IRunStartInputsReader inner, Func<Task> beforeRead) : IRunStartInputsReader
    {
        public async Task<RunStartInputs> ReadAsync(TimeProvider clock, CancellationToken cancellationToken)
        {
            await beforeRead();
            return await inner.ReadAsync(clock, cancellationToken);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalOfReloadedSettingsTheRealClientDoesNotUseSendsNoCvToOpenRouter()
    {
        // The worker built its OpenRouter clients over a preset ranking model; the configuration then reloads to pinned,
        // approvable settings, and they are approved. The clients still send with the preset.
        var marker = $"cv-{Guid.NewGuid():N}";
        var handler = new RecordingHttpHandler { Respond = OpenRouterAnswer };
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            approvable: true,
            cv: FictionalCv(marker),
            openRouter: handler,
            lastSettings: new() { [TelemetryTestSettings.LlmRankingModel] = "@synthetic-preset" });
        _ = run.Host.Services.GetRequiredKeyedService<IChatClient>(LlmSteps.Ranking);
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        configuration[TelemetryTestSettings.LlmRankingModel] = RankingModel;
        await ApproveAsync(run, DateTimeOffset.UtcNow);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var ranking = handler.Requests
            .Where(r => PathOf(r).EndsWith("/chat/completions", StringComparison.Ordinal) && ModelOf(r) != ExtractionModel)
            .ToList();
        Assert.Equal(3, ranking.Count);
        Assert.All(ranking, r => Assert.Equal("@synthetic-preset", ModelOf(r)));
        Assert.All(ranking, r => Assert.DoesNotContain(marker, r.Body, StringComparison.Ordinal));
        Assert.All(ranking, r => Assert.DoesNotContain(CvFirstLine, r.Body, StringComparison.Ordinal));
        Assert.Equal(RankingInputMode.Fallback, summary.RankingInputMode);
        var ownerVersion = await SavedVersionAsync(run.Database);
        var (scores, digests) = await VersionsAsync(run.Database);
        Assert.All(scores, v => Assert.Equal(ownerVersion, v));
        Assert.Equal([ownerVersion], digests);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("limit")]
    [Trait("Category", "Integration")]
    public async Task AnApprovalOfReloadedScreeningSettingsTheRealClientDoesNotUseSendsNoCvToOpenRouter(string changed)
    {
        // The worker built its screening client over an old screening model (or output limit); the configuration then
        // reloads to approvable screening settings, and they are approved. The client still sends with the old setting,
        // so the approval covers requests that are not sent: no CV may reach OpenRouter in that run.
        var marker = $"cv-{Guid.NewGuid():N}";
        var handler = new RecordingHttpHandler { Respond = OpenRouterAnswer };
        var bound = CascadeSettings();
        if (changed == "model")
        {
            bound["Llm:Steps:Screening:Model"] = "synthetic/screen-old";
        }
        else
        {
            bound["Llm:Limits:Screening:MaxOutputTokens"] = "128";
        }

        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            approvable: true,
            cv: FictionalCv(marker),
            openRouter: handler,
            lastSettings: bound);
        _ = run.Host.Services.GetRequiredKeyedService<IChatClient>(LlmSteps.Screening);
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        if (changed == "model")
        {
            configuration["Llm:Steps:Screening:Model"] = ScreeningModel;
        }
        else
        {
            configuration["Llm:Limits:Screening:MaxOutputTokens"] = "50";
        }

        await ApproveAsync(run, DateTimeOffset.UtcNow);

        var summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        var chat = handler.Requests
            .Where(r => PathOf(r).EndsWith("/chat/completions", StringComparison.Ordinal))
            .ToList();
        Assert.All(chat, r => Assert.DoesNotContain(marker, r.Body, StringComparison.Ordinal));
        Assert.All(chat, r => Assert.DoesNotContain(CvFirstLine, r.Body, StringComparison.Ordinal));
        Assert.Equal(RankingInputMode.Fallback, summary.RankingInputMode);
        // The screening client still sends with the setting it bound, not the approved one.
        var screening = chat.Where(r => ModelOf(r) == (changed == "model" ? "synthetic/screen-old" : ScreeningModel)).ToList();
        Assert.Equal(3, screening.Count);
        if (changed == "limit")
        {
            Assert.All(screening, r => Assert.Equal(128, Assert.IsAssignableFrom<JsonValue>(Body(r)["max_tokens"]).GetValue<int>()));
        }
    }

    [Theory]
    [InlineData("Llm:Steps:Tailoring:Model", ExtractionModel)]
    [InlineData("Llm:Limits:Tailoring:MaxInputTokens", "12000")]
    [InlineData("Llm:Limits:Tailoring:MaxOutputTokens", "600")]
    [Trait("Category", "Integration")]
    public async Task ReloadedTailoringApprovalGrantsNoAllowanceOrCvBackedRankingToAStaleClient(string setting, string changed)
    {
        var marker = $"cv-{Guid.NewGuid():N}";
        var handler = new RecordingHttpHandler { Respond = OpenRouterAnswer };
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None,
            savedPreferences: "Fictional preferences.",
            approvable: true,
            cv: FictionalCv(marker),
            openRouter: handler,
            lastSettings: new()
            {
                ["Llm:Steps:Tailoring:Model"] = RankingModel,
                ["Llm:Limits:Tailoring:MaxInputTokens"] = "10000",
                ["Llm:Limits:Tailoring:MaxOutputTokens"] = "500",
                ["CostProjection:Volumes:TailoringAttemptsPerMonth"] = "10",
            });
        _ = run.Host.Services.GetRequiredKeyedService<IChatClient>(LlmSteps.Tailoring);
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        configuration[setting] = changed;
        var now = DateTimeOffset.UtcNow;
        await ApproveAsync(run, now);
        var effective = run.Host.Services.GetRequiredService<EffectiveLlmSettings>();
        var environment = CostApprovals.EnvironmentOf(configuration, run.Host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        Assert.NotNull(await CostApprovals.FindValidAsync(context, configuration, environment, now, CancellationToken.None));

        var allowance = await CostApprovals.FindTailoringAllowanceAsync(context, configuration, effective, environment, now, CancellationToken.None);
        var summary = await run.Pipeline.RunAsync(now.AddHours(1), CancellationToken.None);

        Assert.Equal((RankingInputMode.Fallback, (ApprovedTailoringAllowance?)null), (summary.RankingInputMode, allowance));
        var ranking = handler.Requests
            .Where(r => PathOf(r).EndsWith("/chat/completions", StringComparison.Ordinal) && ModelOf(r) == RankingModel)
            .ToList();
        Assert.Equal(3, ranking.Count);
        Assert.All(ranking, r => Assert.DoesNotContain(marker, r.Body, StringComparison.Ordinal));
        Assert.All(ranking, r => Assert.DoesNotContain(CvFirstLine, r.Body, StringComparison.Ordinal));
    }

    /// <summary>The cascade settings over <see cref="ApprovableSettings"/>: a pinned, priced screening model and both limits.</summary>
    private static Dictionary<string, string?> CascadeSettings() => new()
    {
        ["Ranking:Cascade:Enabled"] = "true",
        ["Llm:Steps:Screening:Model"] = ScreeningModel,
        ["Llm:Limits:Screening:MaxInputTokens"] = "20000",
        ["Llm:Limits:Screening:MaxOutputTokens"] = "50",
        ["CostProjection:Prices:3:Model"] = ScreeningModel,
        ["CostProjection:Prices:3:InputUsdPerMillionTokens"] = "0.1",
        ["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = "0.4",
        ["CostProjection:Prices:3:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:3:RequestUsd"] = "0",
        ["CostProjection:Prices:3:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:3:Coverage"] = "all-charges",
    };

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunRetriedAfterItsDigestCommitFailedSendsNothingToTheModelAndPublishesTheOffersItScored()
    {
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", interceptor: new FailingFirstDigestCommit());

        var failed = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        Assert.Equal(PipelineStageStatus.Succeeded, failed[PipelineStage.Ranking].Status);
        Assert.Equal(PipelineStageStatus.Failed, failed[PipelineStage.Digest].Status);
        Assert.Equal(0, await DigestRowsAsync(run.Database));
        var callsBefore = run.Ranking.Calls.Count;
        Assert.Equal(3, callsBefore);

        var retried = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);

        Assert.Equal(callsBefore, run.Ranking.Calls.Count);
        var digestId = Assert.IsType<long>(retried.DigestId);
        Assert.Equal(
            [await OfferIdAsync(run.Database, "002"), await OfferIdAsync(run.Database, "001"), await OfferIdAsync(run.Database, "003")],
            await DigestOfferIdsAsync(run.Database, digestId));
    }

    /// <summary>Fails the commit of the first transaction that wrote a digests row; later commits go through.</summary>
    private sealed class FailingFirstDigestCommit
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor, Microsoft.EntityFrameworkCore.Diagnostics.IDbTransactionInterceptor
    {
        private int _digestInserts;
        private int _failed;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO digests", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _digestInserts);
            }

            return ValueTask.FromResult(result);
        }

        public ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _digestInserts) > 0 && Interlocked.Exchange(ref _failed, 1) == 0)
            {
                throw new InvalidOperationException("Synthetic failure before the digest commit.");
            }

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvCanaryIsSentToTheModelButNeverReachesExportedSpansLogsConsoleOrTheRunSummary()
    {
        var canary = TelemetryCanary.Create();
        await using var otlp = new OtlpTestReceiver();
        using var output = new CapturedConsole();
        var run = await ArrangeAsync(
            profileFile: ProfileFileKind.None, savedPreferences: "Fictional preferences.", approvable: true, cv: FictionalCv(canary.Value), otlp: otlp);
        await ApproveAsync(run, DateTimeOffset.UtcNow);

        await run.Host.StartAsync();
        PipelineRunSummary summary;
        try
        {
            summary = await run.Pipeline.RunAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None);
        }
        finally
        {
            await run.Host.StopAsync();
        }

        Assert.Equal(RankingInputMode.CvBacked, summary.RankingInputMode);
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(span => span.Name == RankingJob.SpanName)), "no ranking span was exported");
        Assert.True(
            await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.ScopeName == typeof(RankingJob).FullName && l.Body.StartsWith("Ranking run:", StringComparison.Ordinal))),
            "the run's ranking log was not exported");
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
        Assert.DoesNotContain(run.Logs.Entries.SelectMany(e => e.AllText()), t => t.Contains(canary.Value, StringComparison.Ordinal));
        Assert.DoesNotContain(canary.Value, System.Text.Json.JsonSerializer.Serialize(summary), StringComparison.Ordinal);
        Assert.Equal(3, run.Ranking.Calls.Count);
        Assert.All(run.Ranking.Calls, c => Assert.Contains(canary.Value, CvSent(c), StringComparison.Ordinal));
    }

    /// <summary>
    /// Pinned synthetic models, the OpenRouter default endpoint, all six limits, volumes and complete prices: settings
    /// <see cref="CostProjection"/> approves (well under the budget).
    /// </summary>
    private static Dictionary<string, string?> ApprovableSettings() => new()
    {
        [TelemetryTestSettings.LlmExtractionModel] = ExtractionModel,
        [TelemetryTestSettings.LlmRankingModel] = RankingModel,
        // The shipped appsettings.json pins a judge model; blank here means no criteria-judge step.
        ["Llm:Steps:CriteriaJudge:Model"] = string.Empty,
        ["Llm:Limits:Extraction:MaxInputTokens"] = "10000",
        ["Llm:Limits:Extraction:MaxOutputTokens"] = "1000",
        ["Llm:Limits:Ranking:MaxInputTokens"] = "20000",
        ["Llm:Limits:Ranking:MaxOutputTokens"] = "500",
        ["Llm:Limits:Embeddings:MaxInputTokens"] = "2000",
        ["Llm:Limits:Embeddings:MaxBatchSize"] = "16",
        [CostProjection.Volumes.ExtractedOffersPerDay] = "20",
        [CostProjection.Volumes.RankedOffersPerDay] = "10",
        [CostProjection.Volumes.EmbeddedInputsPerDay] = "45",
        [CostProjection.Volumes.CvReplacementsPerMonth] = "2",
        [CostProjection.Volumes.OffersRescoredPerCvReplacement] = "5",
        ["CostProjection:Prices:0:Model"] = ExtractionModel,
        ["CostProjection:Prices:0:InputUsdPerMillionTokens"] = "0.1",
        ["CostProjection:Prices:0:OutputUsdPerMillionTokens"] = "0.4",
        ["CostProjection:Prices:0:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:0:RequestUsd"] = "0.0001",
        ["CostProjection:Prices:0:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:0:Coverage"] = "all-charges",
        ["CostProjection:Prices:1:Model"] = RankingModel,
        ["CostProjection:Prices:1:InputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:1:OutputUsdPerMillionTokens"] = "4",
        ["CostProjection:Prices:1:RequestOverheadTokens"] = "200",
        ["CostProjection:Prices:1:RequestUsd"] = "0.0001",
        ["CostProjection:Prices:1:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:1:Coverage"] = "all-charges",
        ["CostProjection:Prices:2:Model"] = EmbeddingModel,
        ["CostProjection:Prices:2:InputUsdPerMillionTokens"] = "0.02",
        ["CostProjection:Prices:2:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:2:RequestUsd"] = "0.001",
        ["CostProjection:Prices:2:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:2:Coverage"] = "all-charges",
    };

    /// <summary>Records an approval of the host's current settings in its environment, as cost-project does, created at <paramref name="createdAt"/>.</summary>
    private static async Task ApproveAsync(ArrangedRun run, DateTimeOffset createdAt)
    {
        var configuration = run.Host.Services.GetRequiredService<IConfiguration>();
        var projection = CostProjection.Evaluate(configuration);
        Assert.True(projection.Approved, projection.Reason);
        var environment = CostApprovals.EnvironmentOf(configuration, run.Host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
        await using var context = PostgresContainerFixture.NewContext(run.Database);
        context.CostApprovals.Add(new CostApproval(
            environment, Assert.IsType<string>(projection.AssumptionsHash), projection.MonthlyUsd, projection.Warning, "[]", createdAt.ToUniversalTime()));
        await context.SaveChangesAsync();
    }

    private static async Task RevokeApprovalsAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        await context.CostApprovals.ExecuteDeleteAsync();
    }

    /// <summary>The spec's CV-backed version, worked out here from its definition: SHA-256 of the canonical JSON.</summary>
    private static string ExpectedCvVersion(string ownerVersion, string cappedCv)
    {
        static string Sha(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        return Sha($"{{\"profileVersion\":\"{ownerVersion}\",\"inputMode\":\"cv-backed\",\"cv\":\"{Sha(cappedCv)}\"}}");
    }

    /// <summary>A new synthetic offer file the next run ingests, with its scripted extraction and ranking answers.</summary>
    private static async Task AddOfferAsync(ArrangedRun run, string fixture, int score)
    {
        var marker = $"synthetic-{fixture}";
        await File.WriteAllTextAsync(Path.Combine(run.Fixtures, $"offer-{fixture}.json"), new JsonObject
        {
            ["externalId"] = marker,
            ["url"] = $"https://example.test/offers/{marker}",
            ["content"] = $"Made-up offer {marker} for tests from Fictional Company {fixture}.",
        }.ToJsonString());
        run.Extraction.On(marker, ScriptedAnswer.Reply(ExtractionAnswer(fixture), ExtractionCostPerCall));
        run.Ranking.On(marker, ScriptedAnswer.Reply(RankingAnswer(score, $"Synthetic reason {fixture}.", []), RankingCostPerCall));
    }

    /// <summary>The text of a ranking request between the CV-summary delimiters.</summary>
    private static string CvSent(FakeChatCall call)
    {
        var user = Assert.Single(call.Messages, m => m.Role == ChatRole.User).Text;
        var start = user.IndexOf(RankingJob.CvSummaryStart + "\n", StringComparison.Ordinal);
        var end = user.IndexOf("\n" + RankingJob.CvSummaryEnd, StringComparison.Ordinal);
        Assert.True(start >= 0 && end >= start + RankingJob.CvSummaryStart.Length, "the ranking request has no CV-summary section");
        return user[(start + RankingJob.CvSummaryStart.Length + 1)..end];
    }

    /// <summary>The offer ids with an offer_scores row for <paramref name="version"/>, ascending.</summary>
    private static async Task<List<long>> ScoreOffersAsync(string database, string version)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.OfferScores.AsNoTracking().Where(s => s.ProfileVersion == version).OrderBy(s => s.OfferId).Select(s => s.OfferId).ToListAsync();
    }

    /// <summary>Every column of the offer_scores rows of <paramref name="version"/> (one offer, or all), with xmin, so a rewrite shows.</summary>
    private static async Task<List<string>> ScoreRowsAsync(string database, string version, long? offerId = null)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT s.xmin::text || ' ' || to_jsonb(s)::text FROM offer_scores s WHERE s.profile_version = @version AND (@offer::bigint IS NULL OR s.offer_id = @offer) ORDER BY s.offer_id",
            connection);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.Add(new NpgsqlParameter("offer", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)offerId ?? DBNull.Value });
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    // ---- Arrangement ------------------------------------------------------------------------------------------------

    private sealed record ArrangedRun(
        IHost Host,
        IDailyPipeline Pipeline,
        string Database,
        string DeliveryDirectory,
        ScriptedEmbeddingGenerator Embeddings,
        InMemorySpans Spans,
        CollectingLoggerProvider Logs,
        ScriptedChatClient Ranking,
        CountingProfileFileReader FileReads,
        ScriptedChatClient Extraction,
        string Fixtures);

    /// <summary>What <c>Profile:Path</c> points at: nothing (blank), a valid fictional profile or a malformed one.</summary>
    private enum ProfileFileKind
    {
        None,
        Valid,
        Malformed,
    }

    private static string Title(string fixture) => $"Synthetic Engineer {fixture}";

    /// <summary>
    /// A migrated database and the real worker host over the shipped appsettings.json, with: the fixture source over a
    /// temp copy of the synthetic offers, a fictional profile, synthetic digest settings, a temp delivery directory, a
    /// pinned synthetic embedding model, and scripted extraction, ranking and embedding clients that report costs. The
    /// host runs as deployed (Production) with substituted Railway staging markers and <c>PrivateData:Enabled=true</c>,
    /// so the private-data guard is open, unless the test passes another environment, markers or flag.
    /// </summary>
    private async Task<ArrangedRun> ArrangeAsync(
        bool throwFromRanking = false,
        ProfileFileKind profileFile = ProfileFileKind.Valid,
        string? savedPreferences = null,
        Func<string, IChatClient, IChatClient>? wrapRanking = null,
        OtlpTestReceiver? otlp = null,
        bool sourceEnabled = true,
        string? sourceDirectory = null,
        string? deliveryDirectory = null,
        TimeProvider? time = null,
        Exception? rankingException = null,
        int offerCount = 0,
        ScriptedEmbeddingGenerator? embeddings = null,
        ILoggerProvider? slowLogger = null,
        RecordingHttpHandler? openRouter = null,
        string environment = "Production",
        FixedEnvironmentVariables? railway = null,
        string? privateDataEnabled = "true",
        string? deliveryEnabled = "true",
        bool legacyDigestSettings = true,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null,
        HardFilterInput? hardFilters = null,
        bool approvable = false,
        string? cv = null,
        int? maxCvTokens = null,
        int? maxOffers = null,
        Func<string, IChatClient, IChatClient>? wrapExtraction = null,
        Dictionary<string, string?>? lastSettings = null,
        Func<Task>? beforeProfileRead = null,
        IReadOnlyList<IOfferSourceFactory>? sourceFactories = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        if (savedPreferences is not null)
        {
            await SavePreferencesAsync(database, savedPreferences);
        }

        if (cv is not null)
        {
            await SaveCvAsync(database, cv);
        }

        if (hardFilters is not null)
        {
            await SaveHardFiltersAsync(database, hardFilters);
        }

        var fixtures = Directory.CreateDirectory(Path.Combine(_root, "fixtures")).FullName;
        if (offerCount == 0)
        {
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"), "*.json"))
            {
                File.Copy(file, Path.Combine(fixtures, Path.GetFileName(file)));
            }
        }

        var delivery = deliveryDirectory ?? Directory.CreateDirectory(Path.Combine(_root, "delivery")).FullName;
        var extraction = new ScriptedChatClient();
        var ranking = new ScriptedChatClient();
        foreach (var (fixture, score, reason, gaps) in new[]
        {
            ("001", 70, "Good fit for backend work.", new[] { "Python", "Rust" }),
            ("002", 90, "Strong fit for retrieval work.", new[] { "LangGraph" }),
            ("003", 70, "Same score, later offer.", Array.Empty<string>()),
        })
        {
            var marker = $"synthetic-{fixture}";
            extraction.On(marker, ScriptedAnswer.Reply(ExtractionAnswer(fixture), ExtractionCostPerCall));
            ranking.On(marker, throwFromRanking
                ? ScriptedAnswer.Throw(new InvalidOperationException($"synthetic ranking failure {_offerSentinel}"))
                : rankingException is not null
                    ? ScriptedAnswer.Throw(rankingException)
                    : ScriptedAnswer.Reply(RankingAnswer(score, reason, gaps), RankingCostPerCall));
        }

        // Generated synthetic offers with distinct titles, companies and URLs, so none are exact duplicates.
        for (var i = 0; i < offerCount; i++)
        {
            var fixture = (101 + i).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var marker = $"synthetic-{fixture}";
            await File.WriteAllTextAsync(Path.Combine(fixtures, $"offer-{fixture}.json"), new JsonObject
            {
                ["externalId"] = marker,
                ["url"] = $"https://example.test/offers/{marker}",
                ["content"] = $"Made-up offer {marker} for tests from Fictional Company {fixture}.",
            }.ToJsonString());
            extraction.On(marker, ScriptedAnswer.Reply(ExtractionAnswer(fixture), ExtractionCostPerCall));
            ranking.On(marker, ScriptedAnswer.Reply(RankingAnswer(50, "Generated offer.", []), RankingCostPerCall));
        }

        embeddings ??= new ScriptedEmbeddingGenerator().WithCostPerCall(EmbeddingCostPerCall);
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            ["Ingestion:Sources:fixture:Enabled"] = sourceEnabled ? "true" : "false",
            ["Ingestion:Sources:fixture:Directory"] = sourceDirectory ?? fixtures,
            [TelemetryTestSettings.ProfilePath] = profileFile switch
            {
                ProfileFileKind.Valid => WriteProfile(),
                ProfileFileKind.Malformed => WriteMalformedProfile(),
                _ => string.Empty,
            },
            [TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty,
            [TelemetryTestSettings.LlmEmbeddingModel] = EmbeddingModel,
            [PrivateDataGuard.EnabledSetting] = privateDataEnabled,
        };
        if (approvable)
        {
            foreach (var (key, value) in ApprovableSettings())
            {
                settings[key] = value;
            }
        }

        if (maxOffers is { } max)
        {
            settings["Digest:MaxOffers"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (maxCvTokens is { } cap)
        {
            settings["Ranking:MaxCvTokens"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (legacyDigestSettings)
        {
            settings["Digest:LinkSigningKey"] = _signer;
            settings["Digest:FeedbackBaseUrl"] = FeedbackUrl;
            settings["Digest:Delivery:Directory"] = delivery;
        }

        // File delivery is opt-in (#65): most of these tests exercise it, so they turn it on; null leaves it as shipped.
        if (deliveryEnabled is not null)
        {
            settings[DigestDeliveryOptions.EnabledSetting] = deliveryEnabled;
        }

        // One offer at a time: digest ties are ordered by offers.id, so offer ids must follow the fixtures' order.
        settings.TryAdd("Extraction:MaxParallel", "1");
        var builder = WorkerHost.CreateBuilder(["--contentRoot", IsolatedContentRoot(), "--environment", environment]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings));
        builder.Services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
        var fileReads = new CountingProfileFileReader();
        builder.Services.AddSingleton<IProfileFileReader>(fileReads);
        if (time is not null)
        {
            builder.Services.AddSingleton(time);
        }

        if (sourceFactories is not null)
        {
            builder.Services.RemoveAll<IOfferSourceFactory>();
            foreach (var factory in sourceFactories)
            {
                builder.Services.AddSingleton(factory);
            }

            if (!sourceFactories.Any(factory => factory.Kind == OfferSource.RssKind))
            {
                builder.Services.AddSingleton<IOfferSourceFactory, RssOfferSourceFactory>();
            }
        }

        if (beforeProfileRead is not null)
        {
            builder.Services.AddSingleton<IRunStartInputsReader>(provider => new HookedRunStartInputsReader(
                ActivatorUtilities.CreateInstance<RunStartInputsReader>(provider),
                beforeProfileRead));
        }

        if (interceptor is not null)
        {
            builder.Services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(interceptor));
        }

        if (openRouter is null)
        {
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, wrapExtraction is null ? extraction : wrapExtraction(database, extraction));
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, wrapRanking is null ? ranking : wrapRanking(database, ranking));
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
        }
        else
        {
            // The real OpenRouter clients, over the recording handler and a synthetic key.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [TelemetryTestSettings.LlmExtractionModel] = ExtractionModel,
                [TelemetryTestSettings.LlmRankingModel] = RankingModel,
            });
            builder.Services.AddSingleton<ILlmApiKeyProvider>(new FixedLlmApiKeyProvider(SyntheticLlmKey.Create("pipeline")));
            builder.Services.AddHttpClient(LlmServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => openRouter);
        }
        if (lastSettings is not null)
        {
            builder.Configuration.AddInMemoryCollection(lastSettings);
        }

        var spans = new InMemorySpans();
        spans.AttachTo(builder.Services);
        var logs = new CollectingLoggerProvider();
        if (otlp is null)
        {
            builder.Logging.ClearProviders();
        }

        // With a receiver the worker's own providers stay, so its OTLP log exporter is the one the run uses.
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        if (slowLogger is not null)
        {
            builder.Logging.AddProvider(slowLogger);
        }

        configureServices?.Invoke(builder.Services);
        var host = builder.Build();
        _hosts.Add(host);

        // The tracer provider listens only once it is resolved; the tests that don't start the host resolve it here.
        _ = host.Services.GetRequiredService<TracerProvider>();
        return new ArrangedRun(host, host.Services.GetRequiredService<IDailyPipeline>(), database, delivery, embeddings, spans, logs, ranking, fileReads, extraction, fixtures);
    }

    /// <summary>A temp content root with only the shipped appsettings.json: no private/profile.md, nothing from the build output.</summary>
    private string IsolatedContentRoot()
    {
        var contentRoot = Directory.CreateDirectory(Path.Combine(_root, $"content-{Guid.NewGuid():N}")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(contentRoot, "appsettings.json"));
        return contentRoot;
    }

    /// <summary>Saves the owner's preferences as /profile does, and returns the row's version.</summary>
    private static async Task<string> SavePreferencesAsync(string database, string preferences)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var row = await OwnerProfileStore.SaveAsync(context, preferences, DateTimeOffset.UtcNow, CancellationToken.None);
        return row.Version;
    }

    /// <summary>Saves hard filters through the guarded Core store /profile uses, and returns the row's version.</summary>
    private static async Task<string> SaveHardFiltersAsync(string database, HardFilterInput input)
    {
        var filters = Assert.IsType<HardFilters>(HardFilters.Validate(input).Filters);
        await using var context = PostgresContainerFixture.NewContext(database);
        var row = await OwnerProfileStore.SaveHardFiltersAsync(OpenGuard(), context, filters, DateTimeOffset.UtcNow, CancellationToken.None);
        return Assert.IsType<OwnerProfile>(row).Version;
    }

    private static PrivateDataGuard OpenGuard() => new(
        FixedEnvironmentVariables.Staging(),
        new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
        new NamedHostEnvironment(Environments.Production));

    /// <summary>Stores <paramref name="text"/> as the extracted text of the uploaded CV, through the guarded store /cv uses.</summary>
    private static async Task SaveCvAsync(string database, string text)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        await OwnerCvStore.SaveAsync(
            context, OpenGuard(), System.Text.Encoding.UTF8.GetBytes("synthetic cv file"), "cv.pdf", CvContentType.Pdf, text, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private static async Task<string> SavedVersionAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return Assert.IsType<OwnerProfile>(await OwnerProfileStore.FindAsync(context, CancellationToken.None)).Version;
    }

    /// <summary>A fictional profile.md that breaks the format: a must-have line that is not a bullet.</summary>
    private string WriteMalformedProfile()
    {
        var path = Path.Combine(_root, $"malformed-{Guid.NewGuid():N}.md");
        File.WriteAllText(path, $"## CV summary\nTamsin Corbel (fictional) maps imaginary rivers. {_profileSentinel}\n## Must-haves\nnot a bullet\n");
        return path;
    }

    /// <summary>The text of a ranking request between the preferences delimiters.</summary>
    private static string PreferencesSent(FakeChatCall call)
    {
        var user = Assert.Single(call.Messages, m => m.Role == ChatRole.User).Text;
        var start = user.IndexOf(RankingJob.PreferencesStart + "\n", StringComparison.Ordinal);
        var end = user.IndexOf(RankingJob.PreferencesEnd, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "the ranking request has no preferences section");
        return user[(start + RankingJob.PreferencesStart.Length + 1)..end];
    }

    /// <summary>The profile_version of every offer_scores row and every digests row.</summary>
    private static async Task<(List<string> Scores, List<string> Digests)> VersionsAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return (
            await context.OfferScores.AsNoTracking().OrderBy(s => s.OfferId).Select(s => s.ProfileVersion).ToListAsync(),
            await context.Digests.AsNoTracking().OrderBy(d => d.Id).Select(d => d.ProfileVersion).ToListAsync());
    }

    /// <summary>The file-opening seam of <see cref="ProfileFile"/>: counts every physical read of profile.md.</summary>
    private sealed class CountingProfileFileReader : IProfileFileReader
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public byte[] ReadBounded(string path)
        {
            Interlocked.Increment(ref _reads);
            return new ProfileFileReader().ReadBounded(path);
        }
    }

    private string WriteProfile()
    {
        var path = Path.Combine(_root, $"profile-{Guid.NewGuid():N}.md");
        File.WriteAllText(path, $"""
            ## CV summary
            Peregrine Mossbank (fictional) charts imaginary canals. {_profileSentinel}

            ## Must-haves
            - Ranking work on large text collections

            ## Deal-breakers
            - skill: COBOL

            ## Preferences
            - Small teams

            """);
        return path;
    }

    private static string ExtractionAnswer(string fixture) => new JsonObject
    {
        ["title"] = Title(fixture),
        ["company"] = $"Fictional Company {fixture}",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = new JsonArray(),
        // Fixture 002 (the batch's top score) works on site, so a work-mode hard filter can remove it.
        ["workMode"] = fixture == "002" ? "office" : "remote",
        ["locations"] = new JsonArray($"Invented City {fixture}"),
        ["requiredSkills"] = new JsonArray("C#"),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = $"https://example.test/offers/synthetic-{fixture}",
    }.ToJsonString();

    private static string RankingAnswer(int score, string reason, string[] gaps) => new JsonObject
    {
        ["score"] = score,
        ["reason"] = reason,
        ["gaps"] = new JsonArray(gaps.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray()),
    }.ToJsonString();

    private void AssertNoSentinelIn(IEnumerable<CapturedLogEntry> entries)
    {
        foreach (var text in entries.SelectMany(e => e.AllText()))
        {
            Assert.DoesNotContain(_profileSentinel, text, StringComparison.Ordinal);
            Assert.DoesNotContain(_offerSentinel, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Synthetic Engineer", text, StringComparison.Ordinal);
        }
    }

    private static async Task<List<long>> DigestItemIdsAsync(string database, long digestId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.DigestItems.Where(i => i.DigestId == digestId).OrderBy(i => i.Position).Select(i => i.Id).ToListAsync();
    }

    private static string Token(string link) => link[(FeedbackUrl + "?token=").Length..];

    /// <summary>
    /// A logger that stands in for a slow log sink: when an entry with <paramref name="template"/> and the given
    /// stage is written, it advances the fake clock by <paramref name="delay"/>.
    /// </summary>
    private sealed class ClockAdvancingLoggerProvider(FakeTimeProvider time, string template, string? stage, TimeSpan delay) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(time, template, stage, delay);

        public void Dispose()
        {
        }

        private sealed class Logger(FakeTimeProvider time, string template, string? stage, TimeSpan delay) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs
                    && pairs.Any(p => p.Key == "{OriginalFormat}" && p.Value is string format && format.StartsWith(template, StringComparison.Ordinal))
                    && (stage is null || pairs.Any(p => p.Key == "Stage" && Equals(p.Value, stage))))
                {
                    time.Advance(delay);
                }
            }
        }
    }

    /// <summary>
    /// Advances the fake clock by <paramref name="insertDelay"/> when the composer writes its digests row (inside its not
    /// yet committed transaction), and by <paramref name="commitDelay"/> when that transaction's commit has completed,
    /// before CommitAsync returns to the composer.
    /// </summary>
    private sealed class ClockAdvancingDigestInsertAndCommit(FakeTimeProvider time, TimeSpan insertDelay, TimeSpan commitDelay)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor, Microsoft.EntityFrameworkCore.Diagnostics.IDbTransactionInterceptor
    {
        private bool _digestInserted;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO digests", StringComparison.Ordinal))
            {
                _digestInserted = true;
                time.Advance(insertDelay);
            }

            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (_digestInserted)
            {
                _digestInserted = false;
                time.Advance(commitDelay);
            }

            return Task.CompletedTask;
        }
    }

    private static Activity SingleSpan(ArrangedRun run, string name) =>
        Assert.Single(run.Spans.Spans, s => s.Activity.DisplayName == name).Activity;

    /// <summary>
    /// Seeds private rows the pipeline must not touch while the guard is closed: one extracted offer with a score, a
    /// digest with that offer as its item, and a 👍 rating of the item.
    /// </summary>
    private static async Task SeedPrivateRowsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            WITH raw AS (
                INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
                VALUES ('seeded', 'seeded-private-1', now(), 'Made-up seeded offer for tests.', repeat('b', 64)) RETURNING id),
            extracted AS (
                INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, cost_usd, extracted_at)
                SELECT id, repeat('b', 64), 'Succeeded', 1, 0.001, now() FROM raw RETURNING raw_offer_id),
            offer AS (
                INSERT INTO offers (raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills, dedup_group_id)
                SELECT raw_offer_id, 'Seeded Synthetic Engineer', 'https://example.test/offers/seeded-private-1', '{B2B}', '{}', '{C#}', '{}', gen_random_uuid() FROM extracted RETURNING id),
            score AS (
                INSERT INTO offer_scores (offer_id, profile_version, content_hash, status, score, reason, gaps, attempts, cost_usd, scored_at)
                SELECT id, repeat('c', 64), repeat('b', 64), 'Succeeded', 77, 'Seeded reason.', '{Seeded gap}', 1, 0.001, now() FROM offer RETURNING offer_id),
            digest AS (
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('c', 64), 1) RETURNING id),
            item AS (
                INSERT INTO digest_items (digest_id, offer_id, position, score)
                SELECT digest.id, score.offer_id, 1, 77 FROM digest, score RETURNING id)
            INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) SELECT id, 'Up', now() FROM item;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The synthetic fixture offers stored as raw offers of a public source, as if a job board had been read.</summary>
    private static async Task SeedPublicRawOffersAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"), "*.json").Order(StringComparer.Ordinal))
        {
            var payload = await File.ReadAllTextAsync(file);
            await using var command = new NpgsqlCommand(
                "INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash) VALUES ('public', @id, now(), @payload, repeat('d', 64))",
                connection);
            command.Parameters.AddWithValue("id", Path.GetFileNameWithoutExtension(file));
            command.Parameters.AddWithValue("payload", payload);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<long> RawOffersFromAsync(string database, string source)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM raw_offers WHERE source = @source", connection);
        command.Parameters.AddWithValue("source", source);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    /// <summary>Every column of every row of the private tables, with its row version (<c>xmin</c>), so any write shows.</summary>
    private static async Task<List<string>> PrivateRowsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'offer_scores ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM offer_scores t
            UNION ALL SELECT 'digests ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digests t
            UNION ALL SELECT 'digest_items ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digest_items t
            UNION ALL SELECT 'digest_feedback ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digest_feedback t
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task<(long Offers, long Grouped, long Scores)> CountsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT count(*) FROM offers), (SELECT count(*) FROM offers WHERE dedup_group_id IS NOT NULL), (SELECT count(*) FROM offer_scores)",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task<int> DigestRowsAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.Digests.CountAsync();
    }

    private sealed record RenderedOffer(string Title, string Reason, string Gaps, string UpLink, string DownLink);

    /// <summary>Each offer of the HTML body: its decoded title, reason and gaps, and the 👍 and 👎 hrefs in that order.</summary>
    private static List<RenderedOffer> HtmlOffers(string html) =>
        html.Split("<li class=\"offer\">")[1..].Select(block =>
        {
            block = block[..block.IndexOf("</li>", StringComparison.Ordinal)];
            var fields = Field().Matches(block).ToDictionary(m => m.Groups[2].Value, m => WebUtility.HtmlDecode(m.Groups[3].Value));
            var feedback = Anchor().Matches(block[block.IndexOf("class=\"feedback\"", StringComparison.Ordinal)..]);
            Assert.Equal(2, feedback.Count);
            Assert.Equal("👍", feedback[0].Groups[2].Value);
            Assert.Equal("👎", feedback[1].Groups[2].Value);
            return new RenderedOffer(
                fields["title"],
                fields["reason"],
                fields["gaps"],
                WebUtility.HtmlDecode(feedback[0].Groups[1].Value),
                WebUtility.HtmlDecode(feedback[1].Groups[1].Value));
        }).ToList();

    [GeneratedRegex("^https://feedback\\.example\\.test/digest/feedback\\?token=[A-Za-z0-9_-]+$")]
    private static partial Regex TokenLink();

    [GeneratedRegex("<a href=\"([^\"]*)\">([^<]*)</a>")]
    private static partial Regex Anchor();

    [GeneratedRegex("<(h2|p) class=\"([a-z]+)\">(.*?)</(h2|p)>", RegexOptions.Singleline)]
    private static partial Regex Field();
}
