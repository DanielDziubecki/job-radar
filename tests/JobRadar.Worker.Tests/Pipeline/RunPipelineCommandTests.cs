using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Pipeline;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using JobRadar.Worker.Tests.Ingestion;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// The worker's <c>run-pipeline</c> command (#66 AC5–AC8) against a migrated Postgres database, with scripted extraction
/// (a request-aware responder for rehearsal offers), ranking and embedding clients. It writes its report to the
/// process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed partial class RunPipelineCommandTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string EmbeddingModel = "synthetic/embed-pinned";
    private const string UnrelatedMarker = "unrelated-eligible-offer";
    private const string UnrelatedUrl = "https://example.test/offers/unrelated-eligible-offer";

    private static readonly string[] ReportKeys =
        ["run_id", "digest_id", "fixture", "status", "rehearsal_id", "batch_offers", "batch_embedded", "batch_new_groups", "preview_offer_ids", "preview_offer_companies", "input_mode", "hard_filter_rejections", "hard_filter_rejection_ids"];

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-run-pipeline-").FullName;

    // One embedding model for every run of a test, as one deployed model is: distinct inputs get orthogonal vectors.
    private readonly ScriptedEmbeddingGenerator _embeddings = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("normal", false)]
    [InlineData("normal", true)]
    [InlineData("rehearsal", false)]
    [InlineData("rehearsal", true)]
    [InlineData("batch", false)]
    [InlineData("batch", true)]
    public async Task ManualFixtureModesDoNotReadOrFetchManagedSources(string mode, bool preview)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        var factory = new RecordingSourceFactory(OfferSource.RssKind, _ => []);
        await using var context = PostgresContainerFixture.NewContext(database);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync("Example feed", factory.Kind, "https://example.test/feed", null, true, CancellationToken.None);
        var previous = new OfferSourceFetchResult(new DateTimeOffset(2027, 6, 1, 6, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Failed, 2, "source_failed");
        await store.RecordFetchResultAsync(source.ArchiveKey, previous, CancellationToken.None);
        var args = new List<string> { "run-pipeline" };
        var settings = new Dictionary<string, string?>();
        string? batch = null;
        var fixtures = ShippedFixtures();
        if (mode == "batch")
        {
            var seed = await RunAsync(["run-pipeline", "--rehearsal", "--preview"], database, fixtures: fixtures, externalFactory: factory);
            Assert.Equal(0, seed.ExitCode);
            batch = seed.Report["rehearsal_id"];
            args.AddRange(["--batch", batch]);
        }
        else if (mode == "rehearsal")
        {
            args.Add("--rehearsal");
        }
        else
        {
            fixtures = Directory.CreateDirectory(Path.Combine(_root, "regular-fixture")).FullName;
            await File.WriteAllTextAsync(Path.Combine(fixtures, "offer.json"), new JsonObject
            {
                ["externalId"] = UnrelatedMarker,
                ["url"] = UnrelatedUrl,
                ["content"] = $"Made-up offer {UnrelatedMarker} for tests.",
            }.ToJsonString());
            settings["Ingestion:Sources:fixture:Enabled"] = "true";
        }

        if (preview)
        {
            args.Add("--preview");
        }

        var capture = new CapturingCommandInterceptor();
        var run = await RunAsync([.. args], database, fixtures: fixtures, interceptor: capture, settings: settings, externalFactory: factory);

        Assert.NotEmpty(capture.Commands);
        Assert.DoesNotContain(capture.Commands, sql => sql.Contains("offer_sources", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(factory.Created);
        Assert.Empty(factory.Fetched);
        var after = Assert.IsType<OfferSource>(await store.FindAsync(source.Id, CancellationToken.None));
        Assert.Equal(previous, new OfferSourceFetchResult(after.LastRunAt.GetValueOrDefault(), after.LastStatus.GetValueOrDefault(), after.OffersRead.GetValueOrDefault(), after.FailureReason));
        Assert.Equal(0, run.ExitCode);
        Assert.Equal("succeeded", run.Report["status"]);
        Assert.Equal(mode switch { "rehearsal" => "rehearsal", "batch" => "off", _ => "ingested" }, run.Report["fixture"]);
        Assert.Equal("fallback", run.Report["input_mode"]);
        Assert.Equal(preview, run.Report.Keys.Contains("preview_offer_ids"));
        Assert.Equal(preview, run.Report["digest_id"] == "none");
        if (preview)
        {
            Assert.NotEmpty(run.Report["preview_offer_ids"]);
        }

        if (mode == "normal")
        {
            Assert.DoesNotContain("rehearsal_id", run.Report.Keys);
        }
        else
        {
            Assert.Matches("^[0-9a-f]{12}$", run.Report["rehearsal_id"]);
            Assert.Equal("3", run.Report["batch_offers"]);
            if (batch is not null)
            {
                Assert.Equal(batch, run.Report["rehearsal_id"]);
            }
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("true")]
    [InlineData("false")]
    public async Task ManualCommandRejectsConfiguredRssWithoutCreatingAnAdapter(string enabled)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var factory = new RecordingSourceFactory(OfferSource.RssKind, _ => []);

        var run = await RunAsync(["run-pipeline"], database, externalFactory: factory, settings: new()
        {
            ["Ingestion:Sources:board:Kind"] = factory.Kind,
            ["Ingestion:Sources:board:Enabled"] = enabled,
            ["Ingestion:Sources:board:Url"] = "https://example.test/feed",
        });

        Assert.Equal(1, run.ExitCode);
        Assert.Equal("failed", run.Report["status"]);
        Assert.Empty(factory.Created);
        Assert.Empty(factory.Fetched);
    }

    // ---- AC5: the content-free report and exit codes ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APlainRunExitsZeroAndStdoutHoldsOnlyTheRunIdDigestIdFixtureAndStatusLines()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(["run-pipeline"], database);

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Equal(["run_id", "digest_id", "fixture", "input_mode", "hard_filter_rejections", "hard_filter_rejection_ids", "status"], run.Report.Keys);
        Assert.True(Guid.TryParse(run.Report["run_id"], out _));
        Assert.Equal("none", run.Report["digest_id"]);
        Assert.Equal("off", run.Report["fixture"]);
        // No profile: the Ranking stage never took a snapshot, so there is no input mode to name.
        Assert.Equal("none", run.Report["input_mode"]);
        Assert.Equal("0", run.Report["hard_filter_rejections"]);
        Assert.Equal(string.Empty, run.Report["hard_filter_rejection_ids"]);
        Assert.Equal("succeeded", run.Report["status"]);
        Assert.NotEmpty(run.StandardError);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWithAFailedStageExitsOneWithStatusFailedAndNoOfferTextOrExceptionOnStdout()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var fixtures = Directory.CreateDirectory(Path.Combine(_root, "failing")).FullName;
        await File.WriteAllTextAsync(Path.Combine(fixtures, "offer-x.json"), new JsonObject
        {
            ["externalId"] = "failing-1",
            ["url"] = "https://example.test/offers/failing-1",
            ["content"] = $"Made-up offer {canary} for tests.",
        }.ToJsonString());
        var extraction = new ScriptedChatClient().On("failing-1", ScriptedAnswer.Throw(new InvalidOperationException($"synthetic failure {canary}")));

        var run = await RunAsync(["run-pipeline"], database, extraction: extraction, settings: new()
        {
            ["Ingestion:Sources:fixture:Enabled"] = "true",
            ["Ingestion:Sources:fixture:Directory"] = fixtures,
        });

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(["run_id", "digest_id", "fixture", "input_mode", "hard_filter_rejections", "hard_filter_rejection_ids", "status"], run.Report.Keys);
        Assert.Equal("failed", run.Report["status"]);
        Assert.Equal("ingested", run.Report["fixture"]);
        Assert.DoesNotContain(canary.Value, run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), run.StandardOutput, StringComparison.Ordinal);
    }

    // ---- AC6: two rehearsals, each a populated digest of new groups ----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoRehearsalsInARowEachPublishADigestOfOnlyTheirOwnNewlyGroupedBatchAndKeepEarlierDigestsAndRatings()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        await SeedEarlierDigestWithFeedbackAsync(database);
        await SeedUnrelatedOfferAsync(database);
        var earlier = await DigestRowsAsync(database);
        var canary = TelemetryCanary.Create();
        var fixtures = ShippedFixturesWithCanaryTemplate(canary);

        var first = await RunAsync(["run-pipeline", "--rehearsal"], database, fixtures: fixtures);
        var second = await RunAsync(["run-pipeline", "--rehearsal"], database, fixtures: fixtures);

        foreach (var run in new[] { first, second })
        {
            Assert.Equal(0, run.ExitCode);
            Assert.Equal(["run_id", "digest_id", "fixture", "rehearsal_id", "batch_offers", "batch_embedded", "batch_new_groups", "input_mode", "hard_filter_rejections", "hard_filter_rejection_ids", "status"], run.Report.Keys);
            Assert.Equal("rehearsal", run.Report["fixture"]);
            // A saved profile without a CV or a cost approval ranks on the fallback input.
            Assert.Equal("fallback", run.Report["input_mode"]);
            Assert.Matches("^[0-9a-f]{12}$", run.Report["rehearsal_id"]);
            Assert.Equal("4", run.Report["batch_offers"]);
            Assert.Equal("4", run.Report["batch_embedded"]);
            Assert.Equal("4", run.Report["batch_new_groups"]);
            Assert.Equal("succeeded", run.Report["status"]);
            Assert.DoesNotContain(canary.Value, run.StandardOutput, StringComparison.Ordinal);
        }

        Assert.NotEqual(first.Report["rehearsal_id"], second.Report["rehearsal_id"]);
        var firstBatch = await BatchOffersAsync(database, first.Report["rehearsal_id"]);
        var secondBatch = await BatchOffersAsync(database, second.Report["rehearsal_id"]);
        Assert.Empty(firstBatch.Select(o => o.ContentHash).Intersect(secondBatch.Select(o => o.ContentHash)));
        foreach (var (run, batch) in new[] { (first, firstBatch), (second, secondBatch) })
        {
            var id = run.Report["rehearsal_id"];
            Assert.Equal(4, batch.Count);
            Assert.All(batch, o =>
            {
                Assert.StartsWith(id + "-", o.ExternalId, StringComparison.Ordinal);
                Assert.Contains(id, o.Title, StringComparison.Ordinal);
                Assert.Contains(id, o.Company, StringComparison.Ordinal);
                Assert.Contains(id, o.Url, StringComparison.Ordinal);
            });
            var digestId = long.Parse(run.Report["digest_id"], System.Globalization.CultureInfo.InvariantCulture);
            var items = await DigestOfferIdsAsync(database, digestId);
            Assert.NotEmpty(items);
            Assert.All(items, offerId => Assert.Contains(offerId, batch.Select(o => o.OfferId)));
            var shown = await ReadDigestAsOwnerAsync(database, digestId);
            Assert.NotNull(shown);
            Assert.All(shown.Items, item => Assert.Contains(id, item.Title, StringComparison.Ordinal));
        }

        var unrelated = await UnrelatedOfferIdAsync(database);
        Assert.Equal(1, await ScoreCountAsync(database, unrelated));
        Assert.DoesNotContain(unrelated, await AllDigestOfferIdsAsync(database));
        var after = await DigestRowsAsync(database);
        Assert.All(earlier, row => Assert.Contains(row, after));
        Assert.Equal(3, await CountAsync(database, "digests"));
        Assert.Equal(1, after.Count(r => r.StartsWith("digest_feedback ", StringComparison.Ordinal)));
    }

    // ---- AC7: refusals --------------------------------------------------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("--rehearsal")]
    [InlineData("--batch")]
    public async Task WithTheGuardClosedBothBatchModesRefuseWithGuardClosedBeforeAnyQueryAndIngestNothing(string mode)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        string[] args = mode == "--batch" ? ["run-pipeline", "--batch", "0123456789ab"] : ["run-pipeline", "--rehearsal"];

        var run = await RunAsync(args, database, fixtures: ShippedFixtures(), railway: FixedEnvironmentVariables.Production(), interceptor: commands);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=guard_closed"], run.Lines);
        Assert.Equal(0, commands.Count);
        await using var context = PostgresContainerFixture.NewContext(database);
        Assert.Equal(0, await context.RawOffers.CountAsync());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(null)]
    [InlineData("missing")]
    public async Task ARehearsalWithoutAFixtureFolderRefusesWithFolderMissing(string? folder)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        var directory = folder is null ? string.Empty : Path.Combine(_root, "no-such-folder");

        var run = await RunAsync(["run-pipeline", "--rehearsal"], database, fixtures: directory, interceptor: commands);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=folder_missing"], run.Lines);
        Assert.Equal(0, commands.Count);
        await using var context = PostgresContainerFixture.NewContext(database);
        Assert.Equal(0, await context.RawOffers.CountAsync());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("--rehearsal")]
    [InlineData("--batch")]
    public async Task WhenTheGuardClosesWhileWaitingForTheRunLockBothBatchModesRefuseWithoutAnyBatchOrDigestQuery(string mode)
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        var railway = FixedEnvironmentVariables.Staging();
        string[] args = mode == "--batch" ? ["run-pipeline", "--batch", "0123456789ab"] : ["run-pipeline", "--rehearsal"];
        var holder = await HoldRunLockAsync(database);
        Task<CommandRun> pending;
        try
        {
            pending = RunAsync(args, database, fixtures: ShippedFixtures(), railway: railway, interceptor: commands);
            await WaitUntilTheLockIsAwaitedAsync(database);
            railway.Set(PrivateDataGuard.EnvironmentNameVariable, "production");
        }
        finally
        {
            await holder.DisposeAsync();
        }

        var run = await pending.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=guard_closed"], run.Lines);
        Assert.Equal(0, commands.Count);
        await using var context = PostgresContainerFixture.NewContext(database);
        Assert.Equal(0, await context.RawOffers.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMisspelledPreviewFlagIsRefusedAsBadArgumentsAndNothingIsIngestedOrPublished()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);

        var run = await RunAsync(["run-pipeline", "--rehearsal", "--preveiw"], database, fixtures: ShippedFixtures());

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=bad_arguments"], run.Lines);
        Assert.Equal(0, await CountAsync(database, "raw_offers"));
        Assert.Equal(0, await CountAsync(database, "digests"));
    }

    // ---- AC8: preview, then publish exactly the previewed ids -------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APreviewWritesNoDigestAndSkipsDeliveryAndABatchRunThenPublishesExactlyThePreviewedIdsInOrder()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        await SeedUnrelatedOfferAsync(database);
        var sender = new RecordingSender();

        var preview = await RunAsync(["run-pipeline", "--rehearsal", "--preview"], database, fixtures: ShippedFixtures(), sender: sender);

        Assert.Equal(0, preview.ExitCode);
        Assert.Equal(
            ["run_id", "digest_id", "fixture", "rehearsal_id", "batch_offers", "batch_embedded", "batch_new_groups", "input_mode", "hard_filter_rejections", "hard_filter_rejection_ids", "preview_offer_ids", "preview_offer_companies", "status"],
            preview.Report.Keys);
        Assert.Equal("none", preview.Report["digest_id"]);
        var previewIds = preview.Report["preview_offer_ids"].Split(',').Select(long.Parse).ToList();
        Assert.NotEmpty(previewIds);
        var batch = await BatchOffersAsync(database, preview.Report["rehearsal_id"]);
        Assert.All(previewIds, id => Assert.Contains(id, batch.Select(o => o.OfferId)));
        // The rehearsal preview names each top-N offer's company beside its id, in the same order, so the staging
        // check can save the exact Company filter without a database lookup.
        Assert.Equal(
            previewIds.Select(id => batch.Single(o => o.OfferId == id).Company).ToList(),
            preview.Report["preview_offer_companies"].Split(',').ToList());
        Assert.Equal(0, await CountAsync(database, "digests"));
        Assert.Equal(0, await CountAsync(database, "digest_items"));
        Assert.Empty(sender.Sent);
        var rawBefore = await CountAsync(database, "raw_offers");

        var publish = await RunAsync(["run-pipeline", "--batch", preview.Report["rehearsal_id"]], database, sender: sender);

        Assert.Equal(0, publish.ExitCode);
        Assert.Equal(preview.Report["rehearsal_id"], publish.Report["rehearsal_id"]);
        Assert.Equal("off", publish.Report["fixture"]);
        Assert.Equal(rawBefore, await CountAsync(database, "raw_offers"));
        var digestId = long.Parse(publish.Report["digest_id"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(previewIds, await DigestOfferIdsAsync(database, digestId));
        var unrelated = await UnrelatedOfferIdAsync(database);
        Assert.Equal(1, await ScoreCountAsync(database, unrelated));
        Assert.DoesNotContain(unrelated, previewIds);
    }

    // ---- #72 (part of #101): the input mode and the hard-filter rejection report ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACvBackedPreviewThenACompanyFilterPublishesWithTheChosenOfferAsTheOnlyHardFilterRejection()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        await SaveCvAsync(database, "Fictional CV of Ottoline Fenwick.\nTen years of made-up .NET work on invented search products.");
        var settings = CvBackedSettings();
        await ApproveCostAsync(database, settings);

        var preview = await RunAsync(["run-pipeline", "--rehearsal", "--preview"], database, fixtures: ShippedFixtures(), settings: settings);

        Assert.Equal(0, preview.ExitCode);
        Assert.Equal("cv", preview.Report["input_mode"]);
        Assert.Equal("0", preview.Report["hard_filter_rejections"]);
        Assert.Equal(string.Empty, preview.Report["hard_filter_rejection_ids"]);
        var previewIds = preview.Report["preview_offer_ids"].Split(',').Select(long.Parse).ToList();
        Assert.NotEmpty(previewIds);
        var chosen = previewIds[0];

        // The staging check's single Company filter, everything else cleared: the company comes from the preview
        // report itself (preview_offer_companies, in preview_offer_ids order), as the runbook reads it.
        var companies = preview.Report["preview_offer_companies"].Split(',');
        Assert.Equal(previewIds.Count, companies.Length);
        var batch = await BatchOffersAsync(database, preview.Report["rehearsal_id"]);
        Assert.Equal(previewIds.Select(id => batch.Single(o => o.OfferId == id).Company).ToList(), companies.ToList());
        await SaveCompanyFilterAsync(database, companies[0]);

        var publish = await RunAsync(["run-pipeline", "--batch", preview.Report["rehearsal_id"]], database, settings: settings);

        Assert.Equal(0, publish.ExitCode);
        Assert.Equal("cv", publish.Report["input_mode"]);
        Assert.Equal("1", publish.Report["hard_filter_rejections"]);
        Assert.Equal(chosen.ToString(CultureInfo.InvariantCulture), publish.Report["hard_filter_rejection_ids"]);
        var digestId = long.Parse(publish.Report["digest_id"], CultureInfo.InvariantCulture);
        var published = await DigestOfferIdsAsync(database, digestId);
        Assert.DoesNotContain(chosen, published);
        Assert.Equal(previewIds.Where(id => id != chosen).ToList(), published);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnscopedPublicationBetweenPreviewAndBatchLeavesTheRehearsalBatchForTheBatchRunToPublishExactlyThePreviewedIds()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        await SeedUnrelatedOfferAsync(database);

        var preview = await RunAsync(["run-pipeline", "--rehearsal", "--preview"], database, fixtures: ShippedFixtures());
        var previewIds = preview.Report["preview_offer_ids"].Split(',').Select(long.Parse).ToList();
        Assert.NotEmpty(previewIds);

        // A scheduled run's publication selects every eligible group, as a plain run-pipeline does.
        var unscoped = await RunAsync(["run-pipeline"], database);

        Assert.Equal(0, unscoped.ExitCode);
        var unscopedDigest = long.Parse(unscoped.Report["digest_id"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal([await UnrelatedOfferIdAsync(database)], await DigestOfferIdsAsync(database, unscopedDigest));

        var publish = await RunAsync(["run-pipeline", "--batch", preview.Report["rehearsal_id"]], database);

        Assert.Equal(0, publish.ExitCode);
        var digestId = long.Parse(publish.Report["digest_id"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(previewIds, await DigestOfferIdsAsync(database, digestId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APreviewWithATransientRankingFailureListsNothingAndARepeatedBatchPreviewThenPublishesExactlyItsIds()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        var flaky = Ranking().On(
            "Rehearsal Engineer offer-002",
            ScriptedAnswer.Throw(new LlmRequestFailedException(503, "synthetic")),
            ScriptedAnswer.Reply(RankingAnswer(90)));

        var partial = await RunAsync(["run-pipeline", "--rehearsal", "--preview"], database, fixtures: ShippedFixtures(), ranking: flaky);

        Assert.Equal(1, partial.ExitCode);
        Assert.Equal("failed", partial.Report["status"]);
        Assert.Equal(string.Empty, partial.Report["preview_offer_ids"]);
        Assert.Equal(string.Empty, partial.Report["preview_offer_companies"]);
        Assert.Equal(0, await CountAsync(database, "digests"));
        var id = partial.Report["rehearsal_id"];

        var preview = await RunAsync(["run-pipeline", "--batch", id, "--preview"], database);

        Assert.Equal(0, preview.ExitCode);
        var previewIds = preview.Report["preview_offer_ids"].Split(',').Select(long.Parse).ToList();
        Assert.Equal(3, previewIds.Count);
        Assert.Equal(0, await CountAsync(database, "digests"));

        var publish = await RunAsync(["run-pipeline", "--batch", id], database);

        Assert.Equal(0, publish.ExitCode);
        var digestId = long.Parse(publish.Report["digest_id"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(previewIds, await DigestOfferIdsAsync(database, digestId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABatchPublicationWithATransientRankingFailurePublishesNoDigest()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        await SaveProfileAsync(database);
        var flaky = Ranking().On(
            "Rehearsal Engineer offer-002",
            ScriptedAnswer.Throw(new LlmRequestFailedException(503, "synthetic")),
            ScriptedAnswer.Reply(RankingAnswer(90)));

        var run = await RunAsync(["run-pipeline", "--rehearsal"], database, fixtures: ShippedFixtures(), ranking: flaky);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal("failed", run.Report["status"]);
        Assert.Equal("none", run.Report["digest_id"]);
        Assert.Equal(0, await CountAsync(database, "digests"));
    }

    // ---- #72 review: the one-shot command initializes tracing without a started host ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AOneShotRehearsalPreviewEmitsThePipelineRunSpanWithNoCanaryInAnySpan()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var preferencesCanary = TelemetryCanary.Create();
        var cvCanary = TelemetryCanary.Create();
        await SaveProfileAsync(database, $"Fictional preferences for a rehearsal {preferencesCanary}.");
        await SaveCvAsync(database, $"Fictional CV of Ottoline Fenwick {cvCanary}.\nTen years of made-up .NET work on invented search products.");
        var settings = CvBackedSettings();
        await ApproveCostAsync(database, settings);
        var ranking = Ranking();
        var spans = new InMemorySpans();

        var run = await RunAsync(["run-pipeline", "--rehearsal", "--preview"], database, fixtures: ShippedFixtures(), ranking: ranking, settings: settings, spans: spans);

        Assert.Equal(0, run.ExitCode);
        // CV-backed mode under the approval, and the ranking calls really carried the canary-bearing CV: the canary
        // search below proves redaction on the traced command, not an empty run that never touched the private text.
        Assert.Equal("cv", run.Report["input_mode"]);
        Assert.Contains(ranking.Calls, c => c.Messages.Any(m => m.Role == ChatRole.User && m.Text.Contains(cvCanary.Value, StringComparison.Ordinal)));

        // The command builds its host without starting it: it must initialize tracing itself, or no rehearsal span
        // reaches Langfuse and an empty canary search there proves nothing.
        Assert.Contains(spans.Spans, s => s.Activity.DisplayName == DailyPipeline.RunSpanName);
        Assert.All(spans.Spans, s => Assert.Equal(TelemetryServiceCollectionExtensions.WorkerServiceName, s.ServiceName));
        foreach (var span in spans.Spans)
        {
            foreach (var canary in new[] { preferencesCanary, cvCanary })
            {
                Assert.All(span.Activity.TagObjects, tag => Assert.DoesNotContain(canary.Value, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal));
                foreach (var ev in span.Activity.Events)
                {
                    Assert.All(ev.Tags, tag => Assert.DoesNotContain(canary.Value, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal));
                }
            }
        }
    }

    // ---- arrangement ------------------------------------------------------------------------------------------------------

    private sealed record CommandRun(int ExitCode, string StandardOutput, string StandardError)
    {
        public IReadOnlyList<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();

        /// <summary>The key=value lines in order; fails on any other line or an unknown key.</summary>
        public OrderedReport Report
        {
            get
            {
                var report = new OrderedReport();
                foreach (var line in Lines)
                {
                    var match = ReportLine().Match(line);
                    Assert.True(match.Success, "stdout holds a line that is not key=value");
                    Assert.Contains(match.Groups[1].Value, ReportKeys);
                    report.Add(match.Groups[1].Value, match.Groups[2].Value);
                }

                return report;
            }
        }
    }

    private sealed class OrderedReport
    {
        private readonly List<KeyValuePair<string, string>> _entries = [];

        public IReadOnlyList<string> Keys => _entries.Select(e => e.Key).ToList();

        public string this[string key] => _entries.Single(e => e.Key == key).Value;

        public void Add(string key, string value) => _entries.Add(new(key, value));
    }

    // Company names in preview_offer_companies carry spaces; every other value stays ids, counts and modes.
    [GeneratedRegex("^([a-z_]+)=([0-9a-zA-Z,_\\- ]*)$")]
    private static partial Regex ReportLine();

    private async Task<CommandRun> RunAsync(
        string[] args,
        string database,
        string? fixtures = null,
        FixedEnvironmentVariables? railway = null,
        ScriptedChatClient? extraction = null,
        IInterceptor? interceptor = null,
        ScriptedChatClient? ranking = null,
        RecordingSender? sender = null,
        Dictionary<string, string?>? settings = null,
        InMemorySpans? spans = null,
        RecordingSourceFactory? externalFactory = null)
    {
        var all = Settings(database, fixtures, sender is not null, settings);

        int exitCode;
        using var console = new CapturedConsole();
        exitCode = await WorkerHost.RunAsync(args, builder =>
        {
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(all));
            builder.Services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, extraction ?? Extraction());
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, ranking ?? Ranking());
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embeddings);
            if (spans is not null)
            {
                spans.AttachTo(builder.Services);
            }

            if (sender is not null)
            {
                builder.Services.AddSingleton<IDigestSender>(sender);
            }

            if (externalFactory is not null)
            {
                var rss = builder.Services.Single(service => service.ImplementationType == typeof(RssOfferSourceFactory));
                builder.Services.Remove(rss);
                builder.Services.AddSingleton<IOfferSourceFactory>(externalFactory);
            }

            if (interceptor is not null)
            {
                builder.Services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(interceptor));
            }
        });
        return new CommandRun(exitCode, console.StandardOutput, console.StandardError);
    }

    /// <summary>The settings layer a run-pipeline host runs with; the cost approval is priced on the same layer.</summary>
    private static Dictionary<string, string?> Settings(string database, string? fixtures, bool delivery, Dictionary<string, string?>? overrides)
    {
        var all = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            [PrivateDataGuard.EnabledSetting] = "true",
            [TelemetryTestSettings.LlmEmbeddingModel] = EmbeddingModel,
            ["Ingestion:Sources:fixture:Enabled"] = "false",
            ["Ingestion:Sources:fixture:Directory"] = fixtures ?? string.Empty,
            [DigestDeliveryOptions.EnabledSetting] = delivery ? "true" : "false",
        };
        foreach (var (key, value) in overrides ?? [])
        {
            all[key] = value;
        }

        return all;
    }

    /// <summary>
    /// Pinned models, limits, prices and volumes that cost-project approves, on the staging environment, so a run
    /// with an uploaded CV ranks CV-backed under the approval.
    /// </summary>
    private static Dictionary<string, string?> CvBackedSettings() => new()
    {
        ["RAILWAY_ENVIRONMENT_NAME"] = "staging",
        ["Llm:Steps:Extraction:Model"] = "synthetic/extract-pinned",
        ["Llm:Steps:Ranking:Model"] = "synthetic/rank-pinned",
        // The shipped appsettings.json pins a judge model; blank here means no criteria-judge step.
        ["Llm:Steps:CriteriaJudge:Model"] = string.Empty,
        ["Llm:Limits:Extraction:MaxInputTokens"] = "10000",
        ["Llm:Limits:Extraction:MaxOutputTokens"] = "1000",
        ["Llm:Limits:Ranking:MaxInputTokens"] = "20000",
        ["Llm:Limits:Ranking:MaxOutputTokens"] = "500",
        ["Llm:Limits:Embeddings:MaxInputTokens"] = "2000",
        ["Llm:Limits:Embeddings:MaxBatchSize"] = "10",
        ["Extraction:MaxAttempts"] = "2",
        ["Ranking:MaxAttempts"] = "3",
        ["CostProjection:Volumes:ExtractedOffersPerDay"] = "20",
        ["CostProjection:Volumes:RankedOffersPerDay"] = "10",
        ["CostProjection:Volumes:EmbeddedInputsPerDay"] = "45",
        ["CostProjection:Volumes:CvReplacementsPerMonth"] = "2",
        ["CostProjection:Volumes:OffersRescoredPerCvReplacement"] = "5",
        ["CostProjection:Prices:0:Model"] = "synthetic/extract-pinned",
        ["CostProjection:Prices:0:InputUsdPerMillionTokens"] = "0.1",
        ["CostProjection:Prices:0:OutputUsdPerMillionTokens"] = "0.4",
        ["CostProjection:Prices:0:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:0:RequestUsd"] = "0.0001",
        ["CostProjection:Prices:0:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:0:Coverage"] = "all-charges",
        ["CostProjection:Prices:1:Model"] = "synthetic/rank-pinned",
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

    /// <summary>Records the cost approval through the real cost-project command, on the same settings layer.</summary>
    private static async Task ApproveCostAsync(string database, Dictionary<string, string?> overrides)
    {
        var all = Settings(database, fixtures: null, delivery: false, overrides);
        using var console = new CapturedConsole();
        var exitCode = await WorkerHost.RunAsync(["cost-project"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(all));
            builder.Logging.ClearProviders();
        });
        Assert.Equal(0, exitCode);
    }

    /// <summary>Stores a fictional CV through the guarded store /cv uses.</summary>
    private static async Task SaveCvAsync(string database, string text)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        await OwnerCvStore.SaveAsync(
            context, OpenGuard(), Encoding.UTF8.GetBytes("synthetic cv file"), "cv.pdf", CvContentType.Pdf, text, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>Saves exactly one Company hard filter, as the staging check does after the preview.</summary>
    private static async Task SaveCompanyFilterAsync(string database, string company)
    {
        var filters = Assert.IsType<HardFilters>(HardFilters.Validate(new HardFilterInput(Company: company)).Filters);
        await using var context = PostgresContainerFixture.NewContext(database);
        await OwnerProfileStore.SaveHardFiltersAsync(OpenGuard(), context, filters, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private static PrivateDataGuard OpenGuard() => new(
        FixedEnvironmentVariables.Staging(),
        new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
        new NamedHostEnvironment(Microsoft.Extensions.Hosting.Environments.Production));

    /// <summary>Extraction: the unrelated offer by marker; every rehearsal offer from its own request's title, company and URL lines.</summary>
    private static ScriptedChatClient Extraction() => new ScriptedChatClient()
        .On(UnrelatedMarker, ScriptedAnswer.Reply(Answer("Unrelated Synthetic Engineer", "Unrelated Company", UnrelatedUrl)))
        .Respond(RehearsalAnswer);

    /// <summary>Ranking by marker: each template its own score, the unrelated offer above them all.</summary>
    private static ScriptedChatClient Ranking() => new ScriptedChatClient()
        .On(UnrelatedMarker, ScriptedAnswer.Reply(RankingAnswer(99)))
        .On("Seeded Synthetic Engineer", ScriptedAnswer.Reply(RankingAnswer(95)))
        .On("Rehearsal Engineer offer-001", ScriptedAnswer.Reply(RankingAnswer(70)))
        .On("Rehearsal Engineer offer-002", ScriptedAnswer.Reply(RankingAnswer(90)))
        .On("Rehearsal Engineer offer-003", ScriptedAnswer.Reply(RankingAnswer(80)))
        .On("Rehearsal Engineer", ScriptedAnswer.Reply(RankingAnswer(60)));

    /// <summary>The extraction answer built from a rehearsal request's payload lines, or null for any other request.</summary>
    private static ScriptedAnswer? RehearsalAnswer(string user)
    {
        var start = user.IndexOf(ExtractionJob.PayloadStart, StringComparison.Ordinal);
        var end = user.IndexOf(ExtractionJob.PayloadEnd, StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            return null;
        }

        using var payload = JsonDocument.Parse(user[(start + ExtractionJob.PayloadStart.Length)..end]);
        var content = payload.RootElement.GetProperty("content").GetString() ?? string.Empty;
        string? Line(string label) => content.Split('\n').FirstOrDefault(l => l.StartsWith(label, StringComparison.Ordinal))?[label.Length..];
        return Line("Title: ") is { } title && Line("Company: ") is { } company && Line("URL: ") is { } url
            ? ScriptedAnswer.Reply(Answer(title, company, url))
            : null;
    }

    private static string Answer(string title, string company, string url) => new JsonObject
    {
        ["title"] = title,
        ["company"] = company,
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = new JsonArray(),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray("Invented City"),
        ["requiredSkills"] = new JsonArray("C#"),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = url,
    }.ToJsonString();

    private static string RankingAnswer(int score) => new JsonObject
    {
        ["score"] = score,
        ["reason"] = "Synthetic reason.",
        ["gaps"] = new JsonArray(),
    }.ToJsonString();

    private static string ShippedFixtures() => Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures");

    /// <summary>A copy of the shipped fixtures plus a fourth template that carries the canary in its content.</summary>
    private string ShippedFixturesWithCanaryTemplate(TelemetryCanary canary)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "templates")).FullName;
        foreach (var file in Directory.GetFiles(ShippedFixtures(), "*.json"))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        File.WriteAllText(Path.Combine(folder, "offer-canary.json"), new JsonObject
        {
            ["externalId"] = "synthetic-canary",
            ["url"] = "https://example.test/offers/synthetic-canary",
            ["content"] = $"Made-up offer for tests {canary}.",
        }.ToJsonString());
        return folder;
    }

    private static async Task SaveProfileAsync(string database, string preferences = "Fictional preferences for a rehearsal.")
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        await OwnerProfileStore.SaveAsync(context, preferences, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>An extracted, scored, unpublished offer of a public source that ranks above every rehearsal offer.</summary>
    private static async Task SeedUnrelatedOfferAsync(string database)
    {
        var payload = new JsonObject
        {
            ["externalId"] = UnrelatedMarker,
            ["url"] = UnrelatedUrl,
            ["content"] = $"Made-up offer {UnrelatedMarker} for tests.",
        }.ToJsonString();
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash) VALUES ('public', @id, now(), @payload, repeat('e', 64))",
            connection);
        command.Parameters.AddWithValue("id", UnrelatedMarker);
        command.Parameters.AddWithValue("payload", payload);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>An earlier digest of a seeded offer, with a 👍 rating.</summary>
    private static async Task SeedEarlierDigestWithFeedbackAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            WITH raw AS (
                INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
                VALUES ('seeded', 'seeded-1', now(), 'Made-up seeded offer for tests.', repeat('b', 64)) RETURNING id),
            extracted AS (
                INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, cost_usd, extracted_at)
                SELECT id, repeat('b', 64), 'Succeeded', 1, 0.001, now() FROM raw RETURNING raw_offer_id),
            offer AS (
                INSERT INTO offers (raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills, dedup_group_id)
                SELECT raw_offer_id, 'Seeded Synthetic Engineer', 'https://example.test/offers/seeded-1', '{B2B}', '{}', '{C#}', '{}', gen_random_uuid() FROM extracted RETURNING id),
            digest AS (
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('c', 64), 1) RETURNING id),
            item AS (
                INSERT INTO digest_items (digest_id, offer_id, position, score, title, url, reason, gaps)
                SELECT digest.id, offer.id, 1, 77, 'Seeded Synthetic Engineer', 'https://example.test/offers/seeded-1', 'Seeded reason.', '{}' FROM digest, offer RETURNING id)
            INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) SELECT id, 'Up', now() FROM item;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every row of the digest tables with its row version, so any change to an earlier row shows.</summary>
    private static async Task<List<string>> DigestRowsAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'digests ' || t.xmin::text || ' ' || to_jsonb(t)::text FROM digests t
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

    private sealed record BatchOffer(long OfferId, string ExternalId, string ContentHash, string Title, string Company, string Url);

    private static async Task<List<BatchOffer>> BatchOffersAsync(string database, string rehearsalId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var prefix = rehearsalId + "-";
        return await (
                from raw in context.RawOffers
                join offer in context.Offers on raw.Id equals offer.RawOfferId
                where raw.Source == "rehearsal" && raw.ExternalId.StartsWith(prefix)
                orderby offer.Id
                select new BatchOffer(offer.Id, raw.ExternalId, raw.ContentHash, offer.Title, offer.Company ?? string.Empty, offer.Url))
            .ToListAsync();
    }

    private static async Task<List<long>> DigestOfferIdsAsync(string database, long digestId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.DigestItems.Where(i => i.DigestId == digestId).OrderBy(i => i.Position).Select(i => i.OfferId).ToListAsync();
    }

    private static async Task<List<long>> AllDigestOfferIdsAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.DigestItems.Select(i => i.OfferId).ToListAsync();
    }

    private static async Task<long> UnrelatedOfferIdAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.Offers.Where(o => o.Url == UnrelatedUrl).Select(o => o.Id).SingleAsync();
    }

    private static async Task<int> ScoreCountAsync(string database, long offerId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await context.OfferScores.CountAsync(s => s.OfferId == offerId && s.Status == ScoreStatus.Succeeded);
    }

    /// <summary>The digest as the owner's /digests/{id} page reads it, with the guard open as in staging.</summary>
    private static async Task<DigestView?> ReadDigestAsOwnerAsync(string database, long digestId)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        var guard = new PrivateDataGuard(
            FixedEnvironmentVariables.Staging(),
            new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
            new NamedHostEnvironment(Environments.Production));
        return await new DigestReader(context, guard).FindAsync(digestId, CancellationToken.None);
    }

    private static async Task<long> CountAsync(string database, string table)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return table switch
        {
            "digests" => await context.Digests.LongCountAsync(),
            "digest_items" => await context.DigestItems.LongCountAsync(),
            _ => await context.RawOffers.LongCountAsync(),
        };
    }

    /// <summary>
    /// Holds the run lock on a connection of its own, as a run in progress does. The connection is not pooled, so
    /// disposing it ends the session and releases the lock.
    /// </summary>
    private static async Task<IAsyncDisposable> HoldRunLockAsync(string database)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(database) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection);
        command.Parameters.AddWithValue("key", JobRadar.Worker.Pipeline.PostgresPipelineRunGate.LockKey);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    /// <summary>Waits until another session of this database waits for the run lock.</summary>
    private static async Task WaitUntilTheLockIsAwaitedAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
                connection);
            if ((long)(await command.ExecuteScalarAsync() ?? 0L) > 0)
            {
                return;
            }

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "run-pipeline never waited for the run lock");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    /// <summary>A digest sender that records what it was asked to send.</summary>
    private sealed class RecordingSender : IDigestSender
    {
        public ConcurrentQueue<long> Sent { get; } = new();

        public Task<string> SendAsync(ComposedDigest digest, CancellationToken cancellationToken)
        {
            Sent.Enqueue(digest.DigestId);
            return Task.FromResult($"recorded-{digest.DigestId}");
        }
    }
}
