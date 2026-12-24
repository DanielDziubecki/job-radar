using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Deduplication;

/// <summary>
/// Deduplication pass 2 (embedding similarity) against a real Postgres database, with scripted fake embeddings.
/// Unless a test says otherwise the job runs with Threshold 0.80 and WindowDays 7 (both non-default).
/// </summary>
public sealed class SimilarityDeduplicationTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string ModelA = "fake/embed-a";
    private const string ModelB = "fake/embed-b";
    private static readonly DateTimeOffset Day0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    // ---- AC1: a reworded duplicate is merged at the configured threshold ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoRewordedOffersWithCosineAboveTheConfiguredThresholdShareOneGroupWithTheLowerIdAsCanonical()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var m1 = Marker();
        var m2 = Marker();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme Sp. z o.o.", $"Senior .NET Developer {m1}", ["Warszawa"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/jobs/xyz", "ACME Software House", $"Sr. C# Backend Engineer {m2}", ["Warsaw"], Day0.AddDays(3));
        var generator = new ScriptedEmbeddingGenerator().On(m1, 1f, 0f).On(m2, 0.85f, MathF.Sqrt(1 - (0.85f * 0.85f)));
        await using var services = BuildServices(db, generator);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.Equal(groups[first], groups[second]);
        Assert.Equal([Math.Min(first, second)], await CanonicalIdsAsync(db));
    }

    // ---- AC2: below the threshold, or a zero vector, stays apart -------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("cosine-0.79")]
    [InlineData("zero-vector")]
    public async Task OffersBelowTheThresholdOrWithAZeroVectorStayInSeparateGroups(string variant)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var m1 = Marker();
        var m2 = Marker();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Backend Developer {m1}", ["Warszawa"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/2", "Acme Corp", $"Backend Engineer {m2}", ["Warsaw"], Day0);
        var generator = new ScriptedEmbeddingGenerator().On(m1, 1f, 0f);
        _ = variant == "zero-vector"
            ? generator.On(m2, 0f, 0f)
            : generator.On(m2, 0.79f, MathF.Sqrt(1 - (0.79f * 0.79f)));
        await using var services = BuildServices(db, generator);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.NotNull(groups[second]);
        Assert.NotEqual(groups[first], groups[second]);
    }

    // ---- AC3: the configured window is inclusive -----------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(7, true)]
    [InlineData(8, false)]
    public async Task IdenticalOffersAreMergedOnlyWhenFetchedWithinTheConfiguredWindowDays(int daysApart, bool merged)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var m1 = Marker();
        var m2 = Marker();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Data Engineer {m1}", ["Gdańsk"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/2", "Acme Inc", $"Data Engineer II {m2}", ["Gdansk, PL"], Day0.AddDays(daysApart));
        var generator = new ScriptedEmbeddingGenerator().On(m1, 0.6f, 0.8f).On(m2, 0.6f, 0.8f);
        await using var services = BuildServices(db, generator);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.Equal(merged, groups[first] == groups[second]);
    }

    // ---- Threshold = 1 (the inclusive upper bound) still merges identical vectors ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersWithIdenticalVectorsShareOneGroupAtTheStrictestThresholdOfOne()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var m1 = Marker();
        var m2 = Marker();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Backend Developer {m1}", ["Warszawa"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/2", "Acme Corp", $"Backend Engineer {m2}", ["Warsaw"], Day0);
        var generator = new ScriptedEmbeddingGenerator().On(m1, 1f, 1f).On(m2, 1f, 1f);
        await using var services = BuildServices(db, generator, threshold: "1");

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.Equal(groups[first], groups[second]);
    }

    // ---- AC4: a new singleton bridges two exact groups -----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANewOfferSimilarToTwoExactGroupsMergesThemUnderTheLowerGroupAndOnlyItsTextIsEmbedded()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var ma = Marker();
        var mb = Marker();
        var mc = Marker();
        // Each copy shares its representative's exact key but carries its own payload marker, so its text is told apart.
        var a1Text = Marker();
        var a2Text = Marker();
        var b1Text = Marker();
        var b2Text = Marker();
        var a1 = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/a1", "Acme", $"Backend Developer {ma}", ["Warszawa"], Day0, payload: $"Made-up offer {a1Text}");
        var a2 = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/a2", "Acme", $"Backend Developer {ma}", ["Warszawa"], Day0, payload: $"Made-up offer {a2Text}");
        var b1 = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/b1", "Globex", $"Platform Engineer {mb}", ["Gdańsk"], Day0, payload: $"Made-up offer {b1Text}");
        var b2 = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/b2", "Globex", $"Platform Engineer {mb}", ["Gdańsk"], Day0, payload: $"Made-up offer {b2Text}");
        // a1 and b1 are 60° apart (cosine 0.5); c sits between them, 30° from each (cosine 0.866).
        var generator = new ScriptedEmbeddingGenerator()
            .On(ma, 1f, 0f)
            .On(mb, 0.5f, MathF.Sqrt(3) / 2)
            .On(mc, MathF.Sqrt(3) / 2, 0.5f);
        await using var services = BuildServices(db, generator);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await GroupsAsync(db);
        Assert.NotEqual(before[a1], before[b1]);
        var firstRunCalls = generator.Calls.Count;
        var firstRunInputs = generator.Calls.SelectMany(call => call.Inputs).ToList();
        Assert.Equal(2, firstRunInputs.Count);
        Assert.Single(firstRunInputs, i => i.Contains(a1Text, StringComparison.Ordinal));
        Assert.Single(firstRunInputs, i => i.Contains(b1Text, StringComparison.Ordinal));
        var c = await AddOfferAsync(db, "board-c", "https://board-c.test/offers/c", "Initech", $"Backend/Platform Dev {mc}", ["Remote"], Day0.AddDays(1));

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsAsync(db);
        Assert.All(new[] { a1, a2, b1, b2, c }, id => Assert.Equal(before[a1], after[id]));
        Assert.Equal(new DeduplicationRunSummary(3, 0, 1, 0), summary);
        var secondRunInputs = generator.Calls.Skip(firstRunCalls).SelectMany(call => call.Inputs).ToList();
        var input = Assert.Single(secondRunInputs);
        Assert.Contains(mc, input, StringComparison.Ordinal);
        Assert.Equal(3, generator.Inputs.Count);
        Assert.Single(generator.InputsFor(ma));
        Assert.Single(generator.InputsFor(mb));
        Assert.DoesNotContain(generator.Inputs, i => i.Contains(a2Text, StringComparison.Ordinal));
        Assert.DoesNotContain(generator.Inputs, i => i.Contains(b2Text, StringComparison.Ordinal));
        Assert.Equal(new[] { a1, b1, c }.Order(), await EmbeddedOfferIdsAsync(db));
        Assert.DoesNotContain(a2, await EmbeddedOfferIdsAsync(db));
        Assert.DoesNotContain(b2, await EmbeddedOfferIdsAsync(db));
    }

    // ---- AC5: an exact group is embedded once, through its lowest id ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnExactTrioIsEmbeddedOnceThroughItsLowestIdNextToTheUnrelatedOffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var trioMarker = Marker();
        var otherMarker = Marker();
        var t1 = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Developer {trioMarker}", ["Warszawa"], Day0, payload: $"trio-1 {Marker()}");
        var t2 = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/1", "acme", $"developer {trioMarker}", ["warszawa"], Day0, payload: $"trio-2 {Marker()}");
        var t3 = await AddOfferAsync(db, "board-c", "https://board-c.test/offers/1", "ACME", $"DEVELOPER {trioMarker.ToUpperInvariant()}", ["WARSZAWA"], Day0, payload: $"trio-3 {Marker()}");
        var fourth = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/4", "Globex", $"Tester {otherMarker}", ["Gdańsk"], Day0);
        var generator = new ScriptedEmbeddingGenerator();
        await using var services = BuildServices(db, generator);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Equal(2, generator.Inputs.Count);
        Assert.Single(generator.Inputs, i => i.Contains("trio-1", StringComparison.Ordinal));
        Assert.Single(generator.Inputs, i => i.Contains(otherMarker, StringComparison.Ordinal));
        Assert.Equal(new[] { t1, fourth }.Order(), await EmbeddedOfferIdsAsync(db));
        var groups = await GroupsAsync(db);
        Assert.Equal(groups[t1], groups[t2]);
        Assert.Equal(groups[t1], groups[t3]);
    }

    // ---- AC6: each stored row records the model; a rerun changes nothing -----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachRepresentativeHasOneRowRecordingTheModelAndARerunCallsNothingAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var m1 = Marker();
        var m2 = Marker();
        var m3 = Marker();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Developer {m1}", ["Warszawa"], Day0);
        var copy = await AddOfferAsync(db, "board-b", "https://board-a.test/offers/1", "Acme", $"Developer {m1}", ["Warszawa"], Day0);
        var similar = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/2", "Acme SA", $"Software Developer {m2}", ["Warsaw"], Day0);
        var other = await AddOfferAsync(db, "board-c", "https://board-c.test/offers/3", "Globex", $"Tester {m3}", ["Gdańsk"], Day0);
        var generator = new ScriptedEmbeddingGenerator().On(m1, 1f, 0f, 0f).On(m2, 0.99f, 0.14f, 0f).On(m3, 0f, 0f, 1f);
        await using var services = BuildServices(db, generator);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);

        var rows = await EmbeddingRowsAsync(db);

        Assert.Equal(new[] { first, similar, other }.Order(), rows.Keys.Order());
        Assert.DoesNotContain(copy, rows.Keys);
        Assert.All(rows.Values, row =>
        {
            Assert.Equal(ModelA, row.Model);
            Assert.Matches("^[0-9a-f]{64}$", row.TextHash);
            Assert.NotEmpty(row.Vector);
        });

        var callsBefore = generator.Calls.Count;
        var snapshotBefore = await TablesSnapshotAsync(db);

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Equal(callsBefore, generator.Calls.Count);
        Assert.Equal(snapshotBefore, await TablesSnapshotAsync(db));
        Assert.Equal(new DeduplicationRunSummary(0, 0, 0, 0), summary);
    }

    // ---- AC7: a model change re-embeds and never compares across models ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingTheModelReEmbedsBothOffersRecordsTheNewModelAndSplitsThemWhenTheNewVectorsDiffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var m1 = Marker();
        var m2 = Marker();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Backend Developer {m1}", ["Warszawa"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/2", "Acme Corp", $"Backend Engineer {m2}", ["Warsaw"], Day0);
        var generatorA = new ScriptedEmbeddingGenerator().On(m1, 1f, 0f).On(m2, 1f, 0f);
        await using (var servicesA = BuildServices(db, generatorA, ModelA))
        {
            await servicesA.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        var merged = await GroupsAsync(db);
        Assert.Equal(merged[first], merged[second]);
        Assert.All((await EmbeddingRowsAsync(db)).Values, row => Assert.Equal(ModelA, row.Model));
        var generatorB = new ScriptedEmbeddingGenerator().On(m1, 0f, 1f, 0f).On(m2, 0f, 0f, 1f);
        await using var servicesB = BuildServices(db, generatorB, ModelB);

        var summary = await servicesB.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Single(generatorB.InputsFor(m1));
        Assert.Single(generatorB.InputsFor(m2));
        var rows = await EmbeddingRowsAsync(db);
        Assert.Equal(ModelB, rows[first].Model);
        Assert.Equal(ModelB, rows[second].Model);
        Assert.Equal([0f, 1f, 0f], rows[first].Vector);
        Assert.Equal([0f, 0f, 1f], rows[second].Vector);
        var after = await GroupsAsync(db);
        Assert.NotEqual(after[first], after[second]);
        Assert.Equal(1, summary.GroupsSplit);
    }

    // ---- AC8: a re-extracted offer is embedded again from its new text -------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AReExtractedOfferWithANewTitleIsEmbeddedFromTheNewTextAndGroupedByItsNewLinks()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var oldTitle = $"OldTitle{Guid.NewGuid():N}";
        var newTitle = $"NewTitle{Guid.NewGuid():N}";
        var qTitle = $"QTitle{Guid.NewGuid():N}";
        var rTitle = $"RTitle{Guid.NewGuid():N}";
        var moved = await SeedRawAsync(db, "moved");
        var q = await SeedRawAsync(db, "q");
        var r = await SeedRawAsync(db, "r");
        await ExtractAsync(
            db,
            (moved, "Initech", oldTitle, ["Poznań"]),
            (q, "Acme", qTitle, ["Warszawa"]),
            (r, "Globex", rTitle, ["Gdańsk"]));
        var generator = new ScriptedEmbeddingGenerator()
            .On(oldTitle, 1f, 0f)
            .On(qTitle, 1f, 0f)
            .On(newTitle, 0f, 1f)
            .On(rTitle, 0f, 1f);
        await using var services = BuildServices(db, generator);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await GroupsByRawAsync(db);
        Assert.Equal(before[q.Id], before[moved.Id]);
        Assert.NotEqual(before[r.Id], before[moved.Id]);
        var offerIds = await OfferIdsByRawAsync(db);
        var hashBefore = (await EmbeddingRowsAsync(db))[offerIds[moved.Id]].TextHash;

        // Only a non-content payload field changes, so the title is the only change in the canonical text.
        var updated = await ReingestAsync(db, moved);
        await ExtractAsync(db, (updated, "Initech", newTitle, ["Poznań"]));
        Assert.Null((await GroupsByRawAsync(db))[moved.Id]);
        var callsBefore = generator.Calls.Count;

        await job.RunAsync(CancellationToken.None);

        var input = Assert.Single(generator.Calls.Skip(callsBefore).SelectMany(c => c.Inputs));
        Assert.Contains(newTitle, input, StringComparison.Ordinal);
        Assert.DoesNotContain(oldTitle, input, StringComparison.Ordinal);
        Assert.NotEqual(hashBefore, (await EmbeddingRowsAsync(db))[offerIds[moved.Id]].TextHash);
        var after = await GroupsByRawAsync(db);
        Assert.Equal(after[r.Id], after[moved.Id]);
        Assert.NotEqual(after[q.Id], after[moved.Id]);
    }

    // ---- AC9: a failed embedding call writes no group ids and keeps the committed batches --------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedEmbeddingCallLeavesGroupIdsUnchangedKeepsTheFirstBatchAndARerunEmbedsOnlyTheRest()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var mx = Marker();
        var my = Marker();
        var x = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/x", "Acme", $"Backend Developer {mx}", ["Warszawa"], Day0);
        var y = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/y", "Acme Corp", $"Backend Engineer {my}", ["Warsaw"], Day0);
        var first = new ScriptedEmbeddingGenerator().On(mx, 1f, 0f).On(my, 1f, 0f);
        await using (var services = BuildServices(db, first))
        {
            await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        var pairGroup = (await GroupsAsync(db))[x];
        Assert.NotNull(pairGroup);
        Assert.Equal(pairGroup, (await GroupsAsync(db))[y]);
        var singletons = new List<long>();
        for (var i = 0; i < 17; i++)
        {
            singletons.Add(await AddOfferAsync(db, "board-c", $"https://board-c.test/offers/{i}", $"Company {i}", $"Role {i} {Marker()}", [$"City {i}"], Day0));
        }

        var failing = new ScriptedEmbeddingGenerator().ThrowOnCall(2, new LlmRequestFailedException(503, "test"));
        await using (var services = BuildServices(db, failing))
        {
            await Assert.ThrowsAsync<LlmRequestFailedException>(() => services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None));
        }

        var groups = await GroupsAsync(db);
        Assert.Equal(pairGroup, groups[x]);
        Assert.Equal(pairGroup, groups[y]);
        Assert.All(singletons, id => Assert.Null(groups[id]));
        Assert.Equal(new[] { x, y }.Concat(singletons.Take(16)).Order(), await EmbeddedOfferIdsAsync(db));

        var working = new ScriptedEmbeddingGenerator();
        await using (var services = BuildServices(db, working))
        {
            await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        Assert.Single(working.Inputs);
        Assert.Contains("Role 16 ", working.Inputs[0], StringComparison.Ordinal);
        var afterRerun = await GroupsAsync(db);
        Assert.All(singletons, id => Assert.NotNull(afterRerun[id]));
        Assert.Equal(pairGroup, afterRerun[x]);
    }

    // ---- M1-T15 AC2: the run reports the embedding cost the generator reported ------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRunSummaryTotalCostIsTheSumOfTheCostReportedByEveryEmbeddingCall()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        for (var i = 0; i < 17; i++)
        {
            await AddOfferAsync(db, "board-c", $"https://board-c.test/offers/{i}", $"Company {i}", $"Role {i} {Marker()}", [$"City {i}"], Day0);
        }

        var generator = new ScriptedEmbeddingGenerator().WithCostPerCall(0.0025);
        await using var services = BuildServices(db, generator);

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Equal(2, generator.Calls.Count);
        Assert.Equal(0.005m, summary.TotalCostUsd);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRunSummaryTotalCostIsZeroWhenNoEmbeddingCallReportsACost()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Developer {Marker()}", ["Warszawa"], Day0);
        var generator = new ScriptedEmbeddingGenerator();
        await using var services = BuildServices(db, generator);

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Single(generator.Calls);
        Assert.Equal(0m, summary.TotalCostUsd);
    }

    // ---- AC10: a blank model ----------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABlankModelWithOffersToEmbedThrowsNamingTheSettingAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", "Developer", ["Warszawa"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-a.test/offers/1", "Acme", "Developer", ["Warszawa"], Day0);
        var generator = new ScriptedEmbeddingGenerator();
        await using var services = BuildServices(db, generator, model: "  ");

        var error = await Assert.ThrowsAsync<LlmNotConfiguredException>(() => services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None));

        Assert.Equal(LlmOptions.EmbeddingModelSetting, error.Setting);
        Assert.Empty(generator.Calls);
        var groups = await GroupsAsync(db);
        Assert.Null(groups[first]);
        Assert.Null(groups[second]);
        Assert.Empty(await EmbeddedOfferIdsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABlankModelWithAnEmptyOffersTableReportsZeroCounts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var generator = new ScriptedEmbeddingGenerator();
        await using var services = BuildServices(db, generator, model: null);

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new DeduplicationRunSummary(0, 0, 0, 0), summary);
        Assert.Empty(generator.Calls);
    }

    // ---- AC12: the canonical text, and no offer text in logs or spans ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheCanonicalTextHoldsTitleCompanySkillsAndContentButNoMetadataAndNoMarkerReachesLogsOrSpans()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var title = Marker();
        var company = Marker();
        var skill = Marker();
        var content = Marker();
        var meta = Marker();
        var plain = Marker();
        var plainTitle = Marker();
        var jsonPayload = new JsonObject
        {
            ["externalId"] = "synthetic-json",
            ["url"] = "https://example.test/offers/synthetic-json",
            ["notes"] = meta + " " + new string('m', 1200),
            ["content"] = content + " Made-up offer for tests. " + new string('c', 1500),
        }.ToJsonString();
        var plainPayload = plain + " Made-up plain offer for tests. " + new string('p', 1500);
        await AddOfferAsync(db, "board-a", "https://board-a.test/offers/json", company, title, ["Warszawa"], Day0, jsonPayload, [skill, "C#"]);
        await AddOfferAsync(db, "board-b", "https://board-b.test/offers/plain", "Globex", plainTitle, ["Gdańsk"], Day0, plainPayload);
        var generator = new ScriptedEmbeddingGenerator();
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var services = BuildServices(db, generator, logs: logs, spans: spans);
        _ = services.GetRequiredService<TracerProvider>();

        // Other test classes run dedup jobs in parallel and tracer providers listen process-wide, so this run's
        // span is told apart by the trace of a sampled root activity the test starts around it.
        ActivityTraceId traceId;
        using (var root = new Activity("test-root") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.Start())
        {
            traceId = root.TraceId;
            await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        await spans.WaitForAsync(s => s.Activity.OperationName == DeduplicationJob.SpanName && s.Activity.TraceId == traceId);

        var jsonInput = Assert.Single(generator.InputsFor(title));
        Assert.Contains(company, jsonInput, StringComparison.Ordinal);
        Assert.Contains($"{skill}, C#", jsonInput, StringComparison.Ordinal);
        Assert.Contains("Description: " + content, jsonInput, StringComparison.Ordinal);
        Assert.DoesNotContain(meta, jsonInput, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-json", jsonInput, StringComparison.Ordinal);
        Assert.InRange(DescriptionOf(jsonInput).Length, 1, 1000);
        var plainInput = Assert.Single(generator.InputsFor(plainTitle));
        Assert.StartsWith(plain, DescriptionOf(plainInput), StringComparison.Ordinal);
        Assert.InRange(DescriptionOf(plainInput).Length, 1, 1000);

        var markers = new[] { title, company, skill, content, meta, plain, plainTitle };
        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.All(markers, m => Assert.DoesNotContain(m, text, StringComparison.Ordinal))));
        Assert.All(spans.Spans, captured =>
        {
            var activity = captured.Activity;
            var texts = new List<string> { activity.DisplayName, activity.StatusDescription ?? string.Empty };
            texts.AddRange(activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
            foreach (var activityEvent in activity.Events)
            {
                texts.Add(activityEvent.Name);
                texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
            }

            Assert.All(texts, text => Assert.All(markers, m => Assert.DoesNotContain(m, text, StringComparison.Ordinal)));
        });
        var span = Assert.Single(spans.Spans, s => s.Activity.OperationName == DeduplicationJob.SpanName && s.Activity.TraceId == traceId);
        Assert.Equal("2", span.Tag("jobradar.deduplication.offers_embedded"));
        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.Category == typeof(DeduplicationJob).FullName);
        Assert.Equal(2, info.State.Single(p => p.Key == "OffersEmbedded").Value);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AJsonPayloadWhoseContentCannotBeDecodedFallsBackToTheWholePayloadAndTheRunStillGroupsEveryOffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var broken = Marker();
        var other = Marker();
        // A JSON string holding an unpaired surrogate escape parses, but cannot be decoded to a .NET string.
        var undecodablePayload = "{\"externalId\":\"synthetic-broken\",\"content\":\"\\ud800 " + broken + " " + new string('b', 1500) + "\"}";
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/broken", "Acme", $"Backend Developer {broken}", ["Warszawa"], Day0, undecodablePayload);
        var copy = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/broken", "Acme", $"Backend Developer {broken}", ["Warszawa"], Day0, undecodablePayload);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/other", "Globex", $"Data Engineer {other}", ["Gdańsk"], Day0);
        var generator = new ScriptedEmbeddingGenerator().On(broken, 1f, 0f).On(other, 0f, 1f);
        await using var services = BuildServices(db, generator);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var brokenInput = Assert.Single(generator.InputsFor($"Backend Developer {broken}"));
        Assert.StartsWith("{\"externalId\":\"synthetic-broken\"", DescriptionOf(brokenInput), StringComparison.Ordinal);
        Assert.InRange(DescriptionOf(brokenInput).Length, 1, 1000);
        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.Equal(groups[first], groups[copy]);
        Assert.NotNull(groups[second]);
        Assert.NotEqual(groups[first], groups[second]);
    }

    // ---- #39: a representative re-saved during the run is re-read and re-embedded before groups are written ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepresentativeReSavedDuringTheRunIsEmbeddedAgainFromItsNewTextAndKeepsItsSimilarityGroup()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var xOld = Marker();
        var yMark = Marker();
        var xNew = Marker();
        var zMark = Marker();
        var x = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/x", "Acme", "Backend Developer", ["Warszawa"], Day0, ContentPayload(xOld));
        var y = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/y", "Acme Corp", "Backend Engineer", ["Warsaw"], Day0.AddDays(1), ContentPayload(yMark));
        await using (var first = BuildServices(db, new ScriptedEmbeddingGenerator().On(xOld, 1f, 0f).On(yMark, 1f, 0f)))
        {
            await first.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        var pairGroup = (await GroupsAsync(db))[x];
        Assert.NotNull(pairGroup);
        Assert.Equal(pairGroup, (await GroupsAsync(db))[y]);
        var hashBefore = (await EmbeddingRowsAsync(db))[x].TextHash;
        var z = await AddOfferAsync(db, "board-c", "https://board-c.test/offers/z", "Globex", "Tester", ["Gdańsk"], Day0, ContentPayload(zMark));
        var generator = new ScriptedEmbeddingGenerator().On(xNew, 0.95f, MathF.Sqrt(1 - (0.95f * 0.95f))).On(zMark, 0f, 0f, 1f);
        generator.BeforeCall(1, _ => ResaveContentAsync(db, x, ContentPayload(xNew), Day0));
        await using var services = BuildServices(db, generator);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.Equal(pairGroup, groups[x]);
        Assert.Equal(pairGroup, groups[y]);
        Assert.NotNull(groups[z]);
        Assert.NotEqual(pairGroup, groups[z]);
        var expectedXText = $"Title: Backend Developer\nCompany: Acme\nSkills: \nDescription: Made-up offer for tests {xNew}.";
        Assert.Equal(2, generator.Calls.Count);
        var zCall = Assert.Single(generator.Calls[0].Inputs);
        Assert.Contains(zMark, zCall, StringComparison.Ordinal);
        Assert.Equal(expectedXText, Assert.Single(generator.Calls[1].Inputs));
        Assert.Single(generator.InputsFor(xNew));
        var rows = await EmbeddingRowsAsync(db);
        Assert.Equal(ModelA, rows[x].Model);
        Assert.NotEqual(hashBefore, rows[x].TextHash);
        Assert.Equal(Hash(expectedXText), rows[x].TextHash);
        Assert.Contains(z, rows.Keys);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepresentativeReSavedDuringTheRunWithAFreshVectorBelowTheThresholdIsSplitByThatVector()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var xOld = Marker();
        var yMark = Marker();
        var xNew = Marker();
        var zMark = Marker();
        var x = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/x", "Acme", "Backend Developer", ["Warszawa"], Day0, ContentPayload(xOld));
        var y = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/y", "Acme Corp", "Backend Engineer", ["Warsaw"], Day0.AddDays(1), ContentPayload(yMark));
        await using (var first = BuildServices(db, new ScriptedEmbeddingGenerator().On(xOld, 1f, 0f).On(yMark, 1f, 0f)))
        {
            await first.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        var pairGroup = (await GroupsAsync(db))[x];
        Assert.Equal(pairGroup, (await GroupsAsync(db))[y]);
        var hashBefore = (await EmbeddingRowsAsync(db))[x].TextHash;
        await AddOfferAsync(db, "board-c", "https://board-c.test/offers/z", "Globex", "Tester", ["Gdańsk"], Day0, ContentPayload(zMark));
        var generator = new ScriptedEmbeddingGenerator().On(xNew, 0f, 1f).On(zMark, 0f, 0f, 1f);
        generator.BeforeCall(1, _ => ResaveContentAsync(db, x, ContentPayload(xNew), Day0));
        await using var services = BuildServices(db, generator);

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotEqual(groups[x], groups[y]);
        Assert.Equal(1, summary.GroupsSplit);
        var expectedXText = $"Title: Backend Developer\nCompany: Acme\nSkills: \nDescription: Made-up offer for tests {xNew}.";
        Assert.Equal(expectedXText, Assert.Single(generator.InputsFor(xNew)));
        var row = (await EmbeddingRowsAsync(db))[x];
        Assert.Equal([0f, 1f], row.Vector);
        Assert.NotEqual(hashBefore, row.TextHash);
        Assert.Equal(Hash(expectedXText), row.TextHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepresentativeStaleAtEveryAttemptMakesTheRunThrowAfterTheLastAttemptWithNoGroupIdChangedAndKeepsCommittedEmbeddings()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var rMark = Marker();
        var yMark = Marker();
        var zMark = Marker();
        var r = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/r", "Acme", "Backend Developer", ["Warszawa"], Day0, ContentPayload(rMark));
        await AddOfferAsync(db, "board-b", "https://board-b.test/offers/y", "Acme Corp", "Backend Engineer", ["Warsaw"], Day0, ContentPayload(yMark));
        await using (var first = BuildServices(db, new ScriptedEmbeddingGenerator().On(rMark, 1f, 0f).On(yMark, 1f, 0f)))
        {
            await first.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        var z = await AddOfferAsync(db, "board-c", "https://board-c.test/offers/z", "Globex", "Tester", ["Gdańsk"], Day0, ContentPayload(zMark));
        var before = await GroupsAsync(db);
        Assert.Null(before[z]);
        Assert.DoesNotContain(z, await EmbeddedOfferIdsAsync(db));
        var resaved = new List<string>();
        var generator = new ScriptedEmbeddingGenerator();
        generator.BeforeEveryCall(_ =>
        {
            var fresh = Marker();
            resaved.Add(fresh);
            return ResaveContentAsync(db, r, ContentPayload(fresh), Day0);
        });
        await using var services = BuildServices(db, generator);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None));

        Assert.Equal(3, DeduplicationJob.MaxSnapshotAttempts);
        Assert.Equal(3, generator.Calls.Count);
        Assert.Equal(before, await GroupsAsync(db));
        Assert.Contains(z, await EmbeddedOfferIdsAsync(db));
        Assert.All(resaved.Append(rMark).Append(yMark).Append(zMark), m => Assert.DoesNotContain(m, error.Message, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunThatRetriedOnceReportsTheCostAndEmbeddedCountOfBothAttempts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var xOld = Marker();
        var yMark = Marker();
        var xNew = Marker();
        var zMark = Marker();
        var x = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/x", "Acme", "Backend Developer", ["Warszawa"], Day0, ContentPayload(xOld));
        await AddOfferAsync(db, "board-b", "https://board-b.test/offers/y", "Acme Corp", "Backend Engineer", ["Warsaw"], Day0.AddDays(1), ContentPayload(yMark));
        await using (var first = BuildServices(db, new ScriptedEmbeddingGenerator().On(xOld, 1f, 0f).On(yMark, 1f, 0f)))
        {
            await first.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        await AddOfferAsync(db, "board-c", "https://board-c.test/offers/z", "Globex", "Tester", ["Gdańsk"], Day0, ContentPayload(zMark));
        var generator = new ScriptedEmbeddingGenerator().On(xNew, 1f, 0f).On(zMark, 0f, 0f, 1f).WithCostPerCall(0.0025);
        generator.BeforeCall(1, _ => ResaveContentAsync(db, x, ContentPayload(xNew), Day0));
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var services = BuildServices(db, generator, logs: logs, spans: spans);
        _ = services.GetRequiredService<TracerProvider>();

        // Tracer providers listen process-wide, so this run's span is told apart by a sampled test-root trace.
        ActivityTraceId traceId;
        DeduplicationRunSummary summary;
        using (var root = new Activity("test-root") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.Start())
        {
            traceId = root.TraceId;
            summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        await spans.WaitForAsync(s => s.Activity.OperationName == DeduplicationJob.SpanName && s.Activity.TraceId == traceId);

        Assert.Equal(2, generator.Calls.Count);
        Assert.Equal(0.005m, summary.TotalCostUsd);
        var span = Assert.Single(spans.Spans, s => s.Activity.OperationName == DeduplicationJob.SpanName && s.Activity.TraceId == traceId);
        Assert.Equal("2", span.Tag("jobradar.deduplication.offers_embedded"));
        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.Category == typeof(DeduplicationJob).FullName);
        Assert.Equal(2, info.State.Single(p => p.Key == "OffersEmbedded").Value);
    }

    // ---- M1-T11 AC6: an oversized representative is never embedded nor compared --------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepresentativeOverTheEmbeddingInputLimitIsNotSentNorComparedAndStaysInItsExactKeyGroup(bool cachedVector)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var big = Marker();
        var m1 = Marker();
        var m2 = Marker();
        var bigPayload = new JsonObject { ["content"] = $"Made-up oversized offer {big} " + new string('x', 800) }.ToJsonString();
        var oversized = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/big", "Acme", $"Platform Engineer {big}", ["Warszawa"], Day0, bigPayload);
        var sameUrl = await AddOfferAsync(db, "board-b", "https://board-a.test/offers/big", "Other", "Another Title", ["Gdańsk"], Day0);
        var first = await AddOfferAsync(db, "board-a", "https://board-a.test/offers/1", "Acme", $"Backend Developer {m1}", ["Warszawa"], Day0);
        var second = await AddOfferAsync(db, "board-b", "https://board-b.test/offers/2", "Acme Corp", $"Backend Engineer {m2}", ["Warsaw"], Day0);
        var bigText = DeduplicationJob.CanonicalText($"Platform Engineer {big}", "Acme", [], bigPayload);
        Assert.True(Encoding.UTF8.GetByteCount(bigText) > 500);
        float[] cached = [1f, 0f];
        if (cachedVector)
        {
            await using var context = PostgresContainerFixture.NewContext(db);
            context.OfferEmbeddings.Add(new OfferEmbedding(oversized, ModelA, Hash(bigText), cached, Day0));
            await context.SaveChangesAsync();
        }

        // The cached vector equals the normal offers' vectors, so using it would merge the oversized offer with them.
        var generator = new ScriptedEmbeddingGenerator().On(m1, 1f, 0f).On(m2, 1f, 0f);
        await using var services = BuildServices(db, generator, embeddingMaxInputTokens: "500");

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Empty(generator.InputsFor(big));
        Assert.Equal(2, generator.Inputs.Count);
        Assert.Equal(1, summary.OffersTooLargeToEmbed);
        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[oversized]);
        Assert.Equal(groups[oversized], groups[sameUrl]);
        Assert.Equal(groups[first], groups[second]);
        Assert.NotEqual(groups[oversized], groups[first]);
        var rows = await EmbeddingRowsAsync(db);
        if (cachedVector)
        {
            Assert.Equal(cached, rows[oversized].Vector);
            Assert.Equal(Hash(bigText), rows[oversized].TextHash);
        }
        else
        {
            Assert.False(rows.ContainsKey(oversized));
        }
    }

    // ---- M1-T11 AC8: embedding batches follow Llm:Limits:Embeddings:MaxBatchSize -----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FortyFiveRepresentativesWithBatchSizeTenAreEmbeddedInExactlyFiveCallsTheLastWithFiveInputs()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        for (var i = 0; i < 45; i++)
        {
            await AddOfferAsync(db, "board-a", $"https://board-a.test/offers/{i}", $"Company {i}", $"Role {i} {Marker()}", [$"City {i}"], Day0);
        }

        var generator = new ScriptedEmbeddingGenerator();
        await using var services = BuildServices(db, generator, embeddingMaxBatchSize: "10");

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Equal([10, 10, 10, 10, 5], generator.Calls.Select(c => c.Inputs.Count));
        Assert.Equal(0, summary.OffersTooLargeToEmbed);
        Assert.Equal(45, (await EmbeddedOfferIdsAsync(db)).Count);
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private sealed record SeededRaw(long Id, string ExternalId, string Marker, string Url);

    private sealed record EmbeddingRow(string Model, string TextHash, float[] Vector);

    private static string Marker() => $"mark{Guid.NewGuid():N}";

    private static string DescriptionOf(string input)
    {
        const string label = "Description: ";
        var start = input.IndexOf(label, StringComparison.Ordinal);
        Assert.True(start >= 0);
        return input[(start + label.Length)..];
    }

    private static ServiceProvider BuildServices(
        string connectionString,
        ScriptedEmbeddingGenerator generator,
        string? model = ModelA,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null,
        string threshold = "0.80",
        string? embeddingMaxInputTokens = null,
        string? embeddingMaxBatchSize = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        if (spans is not null)
        {
            services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(JobRadarActivitySources.Name));
            spans.AttachTo(services);
        }

        services.AddSingleton(new LlmOptions
        {
            Embeddings = new LlmModelOptions { Model = model },
            Limits = new LlmLimitsOptions
            {
                Embeddings = new LlmEmbeddingLimitsOptions { MaxInputTokens = embeddingMaxInputTokens, MaxBatchSize = embeddingMaxBatchSize },
            },
        });
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(generator);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Deduplication:Similarity:Threshold"] = threshold,
                ["Deduplication:Similarity:WindowDays"] = "7",
            })
            .Build();
        services.AddJobRadarDeduplication(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Saves a raw offer (fetched at <paramref name="fetchedAt"/>) and its normalized offer directly; returns the offer id.</summary>
    private static async Task<long> AddOfferAsync(
        string connectionString,
        string source,
        string url,
        string? company,
        string title,
        string[] locations,
        DateTimeOffset fetchedAt,
        string? payload = null,
        string[]? requiredSkills = null)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        payload ??= $"Made-up offer for tests {Guid.NewGuid():N}";
        var raw = new RawOffer(source, $"ext-{Guid.NewGuid():N}", fetchedAt, payload, Hash(payload));
        await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
        var offer = new Offer(title, url, raw.Id) { Company = company, Locations = locations.ToList(), RequiredSkills = (requiredSkills ?? []).ToList() };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        return offer.Id;
    }

    /// <summary>A JSON payload whose <c>content</c> (the embedded description) carries <paramref name="marker"/>.</summary>
    private static string ContentPayload(string marker) =>
        new JsonObject { ["content"] = $"Made-up offer for tests {marker}." }.ToJsonString();

    /// <summary>
    /// Re-saves the raw offer behind <paramref name="offerId"/> through <see cref="RawOfferStore.SaveAsync"/> (same
    /// source and external id) with a new payload and fetch time, as ingestion does when an offer's content changes.
    /// </summary>
    private static async Task ResaveContentAsync(string connectionString, long offerId, string payload, DateTimeOffset fetchedAt)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var existing = await (
                from o in context.Offers.AsNoTracking()
                join r in context.RawOffers.AsNoTracking() on o.RawOfferId equals r.Id
                where o.Id == offerId
                select new { r.Id, r.Source, r.ExternalId })
            .SingleAsync();
        var raw = new RawOffer(existing.Source, existing.ExternalId, fetchedAt, payload, Hash(payload));
        Assert.Equal(RawOfferSaveResult.Updated, await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None));
        Assert.Equal(existing.Id, raw.Id);
    }

    /// <summary>Saves a fixture-shaped raw offer whose <c>rev</c> field carries a unique marker; <c>content</c> is fixed per external id.</summary>
    private static async Task<SeededRaw> SeedRawAsync(string connectionString, string label)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        return await SaveRawAsync(connectionString, externalId);
    }

    /// <summary>Saves new content under the same raw offer, changing only the <c>rev</c> marker.</summary>
    private static async Task<SeededRaw> ReingestAsync(string connectionString, SeededRaw raw)
    {
        var saved = await SaveRawAsync(connectionString, raw.ExternalId);
        Assert.Equal(raw.Id, saved.Id);
        return saved;
    }

    private static async Task<SeededRaw> SaveRawAsync(string connectionString, string externalId)
    {
        var marker = $"marker-{Guid.NewGuid():N}";
        var url = $"https://example.test/offers/{externalId}";
        var payload = $$"""{ "externalId": "{{externalId}}", "url": "{{url}}", "rev": "{{marker}}", "content": "Made-up offer for tests {{externalId}}." }""";
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer("fixture", externalId, DateTimeOffset.UtcNow, payload, Hash(payload));
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        return new SeededRaw(raw.Id, externalId, marker, url);
    }

    /// <summary>Runs the extraction job with a scripted model that answers each raw offer with the given fields.</summary>
    private static async Task ExtractAsync(string connectionString, params (SeededRaw Raw, string? Company, string Title, string[] Locations)[] answers)
    {
        var fake = new ScriptedChatClient();
        foreach (var (raw, company, title, locations) in answers)
        {
            var answer = new JsonObject
            {
                ["title"] = title,
                ["company"] = company,
                ["seniority"] = null,
                ["contractTypes"] = new JsonArray(),
                ["salaryRanges"] = new JsonArray(),
                ["workMode"] = null,
                ["locations"] = new JsonArray(locations.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()),
                ["requiredSkills"] = new JsonArray(),
                ["niceToHaveSkills"] = new JsonArray(),
                ["postedDate"] = null,
                ["url"] = raw.Url,
            };
            fake.On(raw.Marker, ScriptedAnswer.Reply(answer.ToJsonString()));
        }

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        services.AddSingleton(TimeProvider.System);
        services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, fake);
        // One offer at a time: these tests name the lowest offers.id holder, so offer ids must follow the seeding order.
        services.AddJobRadarExtraction(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Extraction:MaxParallel"] = "1" }).Build());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var summary = await provider.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(answers.Length, summary.Succeeded);
    }

    private static string Hash(string payload) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    private static async Task<Dictionary<long, Guid?>> GroupsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.Offers.AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.DedupGroupId);
    }

    private static async Task<Dictionary<long, Guid?>> GroupsByRawAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.Offers.AsNoTracking().ToDictionaryAsync(o => o.RawOfferId, o => o.DedupGroupId);
    }

    private static async Task<Dictionary<long, long>> OfferIdsByRawAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.Offers.AsNoTracking().ToDictionaryAsync(o => o.RawOfferId, o => o.Id);
    }

    private static async Task<List<long>> CanonicalIdsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await DedupGroupQueries.CanonicalOffers(context).Select(o => o.Id).OrderBy(id => id).ToListAsync();
    }

    private static async Task<List<long>> EmbeddedOfferIdsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.OfferEmbeddings.AsNoTracking().Select(e => e.OfferId).OrderBy(id => id).ToListAsync();
    }

    private static async Task<Dictionary<long, EmbeddingRow>> EmbeddingRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT offer_id, model, text_hash, vector FROM offer_embeddings", connection);
        var rows = new Dictionary<long, EmbeddingRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows[reader.GetInt64(0)] = new EmbeddingRow(reader.GetString(1), reader.GetString(2), reader.GetFieldValue<float[]>(3));
        }

        return rows;
    }

    /// <summary>Every column of every offers and offer_embeddings row with its row version (<c>xmin</c>).</summary>
    private static async Task<List<string>> TablesSnapshotAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'offer ' || o.xmin::text || ' ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'embedding ' || e.xmin::text || ' ' || to_jsonb(e)::text FROM offer_embeddings e
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.NotEmpty(rows);
        return rows;
    }
}
