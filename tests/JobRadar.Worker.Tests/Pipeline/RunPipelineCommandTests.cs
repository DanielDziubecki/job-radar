using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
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
        ["run_id", "digest_id", "fixture", "status", "rehearsal_id", "batch_offers", "batch_embedded", "batch_new_groups", "preview_offer_ids"];

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-run-pipeline-").FullName;

    // One embedding model for every run of a test, as one deployed model is: distinct inputs get orthogonal vectors.
    private readonly ScriptedEmbeddingGenerator _embeddings = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- AC5: the content-free report and exit codes ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APlainRunExitsZeroAndStdoutHoldsOnlyTheRunIdDigestIdFixtureAndStatusLines()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(["run-pipeline"], database);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(["run_id", "digest_id", "fixture", "status"], run.Report.Keys);
        Assert.True(Guid.TryParse(run.Report["run_id"], out _));
        Assert.Equal("none", run.Report["digest_id"]);
        Assert.Equal("off", run.Report["fixture"]);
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
        Assert.Equal(["run_id", "digest_id", "fixture", "status"], run.Report.Keys);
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
            Assert.Equal(["run_id", "digest_id", "fixture", "rehearsal_id", "batch_offers", "batch_embedded", "batch_new_groups", "status"], run.Report.Keys);
            Assert.Equal("rehearsal", run.Report["fixture"]);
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
            ["run_id", "digest_id", "fixture", "rehearsal_id", "batch_offers", "batch_embedded", "batch_new_groups", "preview_offer_ids", "status"],
            preview.Report.Keys);
        Assert.Equal("none", preview.Report["digest_id"]);
        var previewIds = preview.Report["preview_offer_ids"].Split(',').Select(long.Parse).ToList();
        Assert.NotEmpty(previewIds);
        var batch = await BatchOffersAsync(database, preview.Report["rehearsal_id"]);
        Assert.All(previewIds, id => Assert.Contains(id, batch.Select(o => o.OfferId)));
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

    [GeneratedRegex("^([a-z_]+)=([0-9a-zA-Z,_\\-]*)$")]
    private static partial Regex ReportLine();

    private async Task<CommandRun> RunAsync(
        string[] args,
        string database,
        string? fixtures = null,
        FixedEnvironmentVariables? railway = null,
        ScriptedChatClient? extraction = null,
        CountingCommandInterceptor? interceptor = null,
        ScriptedChatClient? ranking = null,
        RecordingSender? sender = null,
        Dictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            [PrivateDataGuard.EnabledSetting] = "true",
            [TelemetryTestSettings.LlmEmbeddingModel] = EmbeddingModel,
            ["Ingestion:Sources:fixture:Enabled"] = "false",
            ["Ingestion:Sources:fixture:Directory"] = fixtures ?? string.Empty,
            [DigestDeliveryOptions.EnabledSetting] = sender is null ? "false" : "true",
        };
        foreach (var (key, value) in settings ?? [])
        {
            all[key] = value;
        }

        int exitCode;
        using var console = new CapturedConsole();
        exitCode = await WorkerHost.RunAsync(args, builder =>
        {
            builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(all));
            builder.Services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, extraction ?? Extraction());
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, ranking ?? Ranking());
            builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embeddings);
            if (sender is not null)
            {
                builder.Services.AddSingleton<IDigestSender>(sender);
            }

            if (interceptor is not null)
            {
                builder.Services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(interceptor));
            }
        });
        return new CommandRun(exitCode, console.StandardOutput, console.StandardError);
    }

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

    private static async Task SaveProfileAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        await OwnerProfileStore.SaveAsync(context, "Fictional preferences for a rehearsal.", DateTimeOffset.UtcNow, CancellationToken.None);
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
