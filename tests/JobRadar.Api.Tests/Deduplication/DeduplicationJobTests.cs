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
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Deduplication;

/// <summary>Deduplication pass 1 (exact keys) against a real Postgres database; pass 2 sees only dissimilar vectors.</summary>
public sealed class DeduplicationJobTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    // ---- AC1: two sources and a repost end up in one group --------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheSameOfferFromTwoSourcesAndARepostWithANewExternalIdShareOneGroupWithTheLowestIdAsCanonical()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var boardA = await AddOfferAsync(db, "board-a", "ext-1", "https://board-a.test/offers/1", "Acme Sp. z o.o.", "Senior .NET Developer", ["Kraków", "Warszawa"]);
        var boardB = await AddOfferAsync(db, "board-b", "xyz-9", "https://board-b.test/jobs/xyz-9", "  acme  sp. z o.o.", "senior .net developer", ["warszawa", "Krakow"]);
        var repost = await AddOfferAsync(db, "board-a", "ext-2", "https://board-a.test/offers/2", "ACME SP. Z O.O.", "Senior  .NET Developer ", ["Krakow", "Warszawa"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[boardA]);
        Assert.Equal(groups[boardA], groups[boardB]);
        Assert.Equal(groups[boardA], groups[repost]);
        var canonical = await CanonicalIdsAsync(db);
        Assert.Equal([Math.Min(boardA, Math.Min(boardB, repost))], canonical);
    }

    // ---- AC2: the same URL after normalization ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoOffersWithDifferentTextButTheSameNormalizedUrlShareOneGroup()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await AddOfferAsync(db, "board-a", "1", "https://www.Example.test/offers/1/?utm_source=x#top", "Acme", "Backend Developer", ["Warszawa"]);
        var second = await AddOfferAsync(db, "board-b", "1", "http://example.test/offers/1", "Other Corp", "Platform Engineer", ["Gdańsk"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.Equal(groups[first], groups[second]);
    }

    // ---- AC3: distinct offers from the same company stay separate ---------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DistinctOffersFromTheSameCompanyStayInSeparateGroupsEachItsOwnCanonical()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var backend = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "Acme", "Backend Developer", ["Warszawa"]);
        var frontend = await AddOfferAsync(db, "board-a", "2", "https://board-a.test/offers/2", "Acme", "Frontend Developer", ["Warszawa"]);
        var backendGdansk = await AddOfferAsync(db, "board-a", "3", "https://board-a.test/offers/3", "Acme", "Backend Developer", ["Gdańsk"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.All(groups.Values, g => Assert.NotNull(g));
        Assert.Equal(3, groups.Values.Distinct().Count());
        Assert.Equal(new[] { backend, frontend, backendGdansk }.Order(), await CanonicalIdsAsync(db));
    }

    // ---- AC4: the text key is normalized -----------------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("case")]
    [InlineData("whitespace")]
    [InlineData("diacritics")]
    [InlineData("location-order")]
    [InlineData("repeated-location")]
    public async Task OffersWhoseTextDiffersOnlyInNormalizationShareOneGroup(string variant)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var (company, title, locations) = variant switch
        {
            "case" => ("ACME SPÓŁKA", "SENIOR DEVELOPER", new[] { "ŁÓDŹ", "KRAKÓW" }),
            "whitespace" => ("  Acme   Spółka ", "Senior\tDeveloper", new[] { " Łódź ", "Kraków  " }),
            "diacritics" => ("Acme Spolka", "Senior Developer", new[] { "Lodz", "Krakow" }),
            "location-order" => ("Acme Spółka", "Senior Developer", new[] { "Kraków", "Łódź" }),
            _ => ("Acme Spółka", "Senior Developer", new[] { "Łódź", "Kraków", "Łódź" }),
        };
        var original = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "Acme Spółka", "Senior Developer", ["Łódź", "Kraków"]);
        var variantOffer = await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", company, title, locations);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[original]);
        Assert.Equal(groups[original], groups[variantOffer]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersWhoseTextDiffersOnlyByACaseFoldEquivalentThatLowercasingMissesShareOneGroup()
    {
        // Capital sigma lowercases to σ while final sigma stays ς, yet both fold to σ.
        var db = await postgres.CreateMigratedDatabaseAsync();
        var upper = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "ΟΔΟΣ", "Senior Developer", ["Warszawa"]);
        var lower = await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", "οδος", "Senior Developer", ["Warszawa"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[upper]);
        Assert.Equal(groups[upper], groups[lower]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OffersWhoseTextDiffersOnlyByALigatureThatFullCaseFoldingExpandsShareOneGroup()
    {
        // The "ffi" ligature (U+FB03) has no lower/upper pair and no canonical decomposition; full case folding expands it.
        var db = await postgres.CreateMigratedDatabaseAsync();
        var ligature = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "Acme", "O\uFB03ce Manager", ["Warszawa"]);
        var plain = await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", "Acme", "Office Manager", ["Warszawa"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[ligature]);
        Assert.Equal(groups[ligature], groups[plain]);
    }

    // ---- AC5: no company, and location boundaries ------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task OffersWithoutACompanyAndTheSameTitleAndLocationsStaySeparate(string? company)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", company, "Senior Developer", ["Warszawa"]);
        var second = await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", company, "Senior Developer", ["Warszawa"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.NotNull(groups[second]);
        Assert.NotEqual(groups[first], groups[second]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OneLocationWithACommaAndTwoLocationsStaySeparate()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "Acme", "Developer", ["Paris, France"]);
        var second = await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", "Acme", "Developer", ["Paris", "France"]);
        await using var services = BuildServices(db);

        await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        var groups = await GroupsAsync(db);
        Assert.NotNull(groups[first]);
        Assert.NotEqual(groups[first], groups[second]);
    }

    // ---- AC6: a new offer joins an existing group ------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("url")]
    [InlineData("text")]
    public async Task ANewOfferMatchingAnExistingGroupJoinsItWithoutChangingTheGroup(string matchBy)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "Acme", "Developer", ["Warszawa"]);
        var second = await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", "acme", "developer", ["warszawa"]);
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await GroupsAsync(db);
        var canonicalBefore = await CanonicalIdsAsync(db);
        var added = matchBy == "url"
            ? await AddOfferAsync(db, "board-c", "1", "https://board-a.test/offers/1/", "Totally Different", "Other Role", [])
            : await AddOfferAsync(db, "board-c", "1", "https://board-c.test/offers/1", "ACME", "Developer", ["Warszawa"]);

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsAsync(db);
        Assert.Equal(before[first], after[first]);
        Assert.Equal(before[second], after[second]);
        Assert.Equal(before[first], after[added]);
        Assert.Equal(canonicalBefore, await CanonicalIdsAsync(db));
        Assert.Equal(new DeduplicationRunSummary(1, 0, 0, 0), summary);
    }

    // ---- AC7: a new offer bridges two groups -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANewOfferBridgingTwoGroupsMergesThemUnderTheGroupWithTheLowerCanonical()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a1 = await AddOfferAsync(db, "board-a", "a1", "https://board-a.test/offers/a1", "Acme", "Backend Developer", ["Warszawa"]);
        var a2 = await AddOfferAsync(db, "board-b", "a2", "https://board-b.test/offers/a2", "Acme", "Backend Developer", ["Warszawa"]);
        var b1 = await AddOfferAsync(db, "board-a", "b1", "https://board-a.test/offers/b1", "Globex", "Data Engineer", ["Gdańsk"]);
        var b2 = await AddOfferAsync(db, "board-b", "b2", "https://board-b.test/offers/b2", "Globex", "Data Engineer", ["Gdańsk"]);
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await GroupsAsync(db);
        Assert.NotEqual(before[a1], before[b1]);
        var x = await AddOfferAsync(db, "board-c", "x", "https://board-a.test/offers/a1", "Globex", "Data Engineer", ["Gdańsk"]);

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsAsync(db);
        Assert.All(new[] { a1, a2, b1, b2, x }, id => Assert.Equal(before[a1], after[id]));
        Assert.Equal([a1], await CanonicalIdsAsync(db));
        Assert.Equal(new DeduplicationRunSummary(3, 0, 1, 0), summary);
    }

    // ---- AC8: a rerun without changes changes nothing --------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARerunWithoutChangesWritesNothingAndReportsZeroCounts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await AddOfferAsync(db, "board-a", "1", "https://board-a.test/offers/1", "Acme", "Developer", ["Warszawa"]);
        await AddOfferAsync(db, "board-b", "1", "https://board-b.test/offers/1", "Acme", "Developer", ["Warszawa"]);
        await AddOfferAsync(db, "board-a", "2", "https://board-a.test/offers/2", "Acme", "Tester", ["Warszawa"]);
        await AddOfferAsync(db, "board-a", "3", "https://board-a.test/offers/3", null, "Tester", []);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var payload = $"Made-up offer for tests {Guid.NewGuid():N}";
            var raw = new RawOffer("board-c", "full", DateTimeOffset.UtcNow, payload, Hash(payload));
            await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
            context.Offers.Add(new Offer("Senior .NET / AI Engineer", "https://board-c.test/offers/full", raw.Id)
            {
                Company = "Acme",
                Seniority = "Senior",
                ContractTypes = ["B2B", "UoP"],
                SalaryRanges = [new SalaryRange("B2B", 180.50m, 220.75m, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 20000m, null, "PLN", SalaryPeriod.Month)],
                WorkMode = "Hybrid",
                Locations = ["Warszawa", "Kraków"],
                RequiredSkills = ["C#", "Postgres"],
                NiceToHaveSkills = ["LangGraph"],
                PostedDate = new DateOnly(2026, 12, 1),
            });
            await context.SaveChangesAsync();
        }

        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await OffersSnapshotAsync(db);

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Equal(before, await OffersSnapshotAsync(db));
        Assert.Equal(new DeduplicationRunSummary(0, 0, 0, 0), summary);
    }

    // ---- AC9: an empty table ---------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunOnAnEmptyOffersTableReportsZeroCounts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var services = BuildServices(db);

        var summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new DeduplicationRunSummary(0, 0, 0, 0), summary);
    }

    // ---- AC10: a re-extracted offer is grouped again by its current keys --------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReExtractedOfferIsGroupedByItsNewKeysAndTheOtherMembersKeepTheirGroup(bool matchesAnotherGroup)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var p = await SeedRawAsync(db, "p");
        var q = await SeedRawAsync(db, "q");
        var moved = await SeedRawAsync(db, "moved");
        var other = await SeedRawAsync(db, "other");
        await ExtractAsync(
            db,
            (p, "Acme", "Developer", ["Warszawa"]),
            (q, "Acme", "Developer", ["Warszawa"]),
            (moved, "Acme", "Developer", ["Warszawa"]),
            (other, "Globex", "Tester", ["Gdańsk"]));
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await GroupsByRawAsync(db);
        Assert.Equal(before[p.Id], before[moved.Id]);
        var updated = await ReingestAsync(db, moved, $"https://example.test/offers/{moved.ExternalId}/v2");
        await ExtractAsync(db, matchesAnotherGroup ? (updated, "GLOBEX", "tester", ["Gdansk"]) : (updated, "Initech", "Architect", ["Poznań"]));
        Assert.Null((await GroupsByRawAsync(db))[moved.Id]);

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsByRawAsync(db);
        Assert.Equal(before[p.Id], after[p.Id]);
        Assert.Equal(before[q.Id], after[q.Id]);
        Assert.Equal(before[other.Id], after[other.Id]);
        if (matchesAnotherGroup)
        {
            Assert.Equal(before[other.Id], after[moved.Id]);
            Assert.Equal(new DeduplicationRunSummary(1, 0, 0, 0), summary);
        }
        else
        {
            Assert.NotNull(after[moved.Id]);
            Assert.DoesNotContain(after[moved.Id], new[] { before[p.Id], before[other.Id] });
            Assert.Equal(new DeduplicationRunSummary(1, 1, 0, 0), summary);
        }

        // p stays canonical of its group. The moved offer was extracted before "other", so its offers.id is lower
        // and it leads the group it joins.
        var offerIds = await OfferIdsByRawAsync(db);
        Assert.True(offerIds[moved.Id] < offerIds[other.Id]);
        var expectedCanonical = matchesAnotherGroup
            ? new[] { offerIds[p.Id], offerIds[moved.Id] }
            : new[] { offerIds[p.Id], offerIds[moved.Id], offerIds[other.Id] };
        Assert.Equal(expectedCanonical.Order(), await CanonicalIdsAsync(db));
    }

    // ---- AC11: removing the bridge splits a merged group ------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReExtractingTheBridgingOfferSplitsTheMergedGroupAndTheLowerSideKeepsItsId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a1 = await SeedRawAsync(db, "a1");
        var a2 = await SeedRawAsync(db, "a2");
        var b1 = await SeedRawAsync(db, "b1");
        var b2 = await SeedRawAsync(db, "b2");
        await ExtractAsync(
            db,
            (a1, "Acme", "Backend Developer", ["Warszawa"]),
            (a2, "Acme", "Backend Developer", ["Warszawa"]),
            (b1, "Globex", "Data Engineer", ["Gdańsk"]),
            (b2, "Globex", "Data Engineer", ["Gdańsk"]));
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var initial = await GroupsByRawAsync(db);
        var x = await SeedRawAsync(db, "x", a1.Url);
        await ExtractAsync(db, (x, "Globex", "Data Engineer", ["Gdańsk"]));
        await job.RunAsync(CancellationToken.None);
        var merged = await GroupsByRawAsync(db);
        Assert.All(new[] { a1, a2, b1, b2, x }, r => Assert.Equal(initial[a1.Id], merged[r.Id]));
        var updatedX = await ReingestAsync(db, x, $"https://example.test/offers/{x.ExternalId}/v2");
        await ExtractAsync(db, (updatedX, "Initech", "Architect", ["Poznań"]));

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsByRawAsync(db);
        Assert.Equal(initial[a1.Id], after[a1.Id]);
        Assert.Equal(initial[a1.Id], after[a2.Id]);
        Assert.NotNull(after[b1.Id]);
        Assert.Equal(after[b1.Id], after[b2.Id]);
        Assert.NotNull(after[x.Id]);
        Assert.Equal(3, new[] { after[a1.Id], after[b1.Id], after[x.Id] }.Distinct().Count());
        var offerIds = await OfferIdsByRawAsync(db);
        Assert.Equal(new[] { offerIds[a1.Id], offerIds[b1.Id], offerIds[x.Id] }.Order(), await CanonicalIdsAsync(db));
        Assert.Equal(new DeduplicationRunSummary(3, 2, 0, 1), summary);
    }

    // ---- AC12: the canonical offer was the only link -----------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhenTheCanonicalBridgeIsReExtractedTheLowestRemainingHolderKeepsTheIdAndTheBridgeGetsANewOne()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var p = await SeedRawAsync(db, "p");
        var q = await SeedRawAsync(db, "q", p.Url);
        var r = await SeedRawAsync(db, "r");
        await ExtractAsync(
            db,
            (p, "Acme", "Developer", ["Warszawa"]),
            (q, "Globex", "Tester", ["Gdańsk"]),
            (r, "Acme", "Developer", ["Warszawa"]));
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var before = await GroupsByRawAsync(db);
        var g = before[p.Id];
        Assert.All(new[] { q, r }, s => Assert.Equal(g, before[s.Id]));
        var updatedP = await ReingestAsync(db, p, $"https://example.test/offers/{p.ExternalId}/v2");
        await ExtractAsync(db, (updatedP, "Initech", "Architect", ["Poznań"]));

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsByRawAsync(db);
        Assert.Equal(g, after[q.Id]);
        Assert.NotNull(after[r.Id]);
        Assert.NotNull(after[p.Id]);
        Assert.Equal(3, new[] { g, after[r.Id], after[p.Id] }.Distinct().Count());
        var offerIds = await OfferIdsByRawAsync(db);
        Assert.NotNull(g);
        var canonical = await CanonicalOffersAsync(db);
        Assert.Equal(offerIds[q.Id], canonical[g.Value]);
        Assert.Equal(new DeduplicationRunSummary(2, 2, 0, 1), summary);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhenTheCanonicalBridgeStaysLinkedToOneSideTheLowestRemainingHolderStillKeepsTheId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var p = await SeedRawAsync(db, "p");
        var q = await SeedRawAsync(db, "q", p.Url);
        var r = await SeedRawAsync(db, "r");
        await ExtractAsync(
            db,
            (p, "Acme", "Developer", ["Warszawa"]),
            (q, "Globex", "Tester", ["Gdańsk"]),
            (r, "Acme", "Developer", ["Warszawa"]));
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var g = (await GroupsByRawAsync(db))[p.Id];

        // P loses its URL link to Q but keeps its company/title/locations link to R.
        var updatedP = await ReingestAsync(db, p, $"https://example.test/offers/{p.ExternalId}/v2");
        await ExtractAsync(db, (updatedP, "Acme", "Developer", ["Warszawa"]));
        var offerIds = await OfferIdsByRawAsync(db);
        Assert.True(offerIds[p.Id] < offerIds[q.Id] && offerIds[q.Id] < offerIds[r.Id]);
        var reset = await GroupsByRawAsync(db);
        Assert.NotNull(g);
        Assert.Null(reset[p.Id]);
        Assert.All(new[] { q, r }, s => Assert.Equal(g, reset[s.Id]));

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsByRawAsync(db);
        Assert.Equal(g, after[q.Id]);
        Assert.NotNull(after[p.Id]);
        Assert.NotEqual(g, after[p.Id]);
        Assert.Equal(after[p.Id], after[r.Id]);
        Assert.Equal(new DeduplicationRunSummary(2, 1, 0, 1), summary);
        var canonical = await CanonicalOffersAsync(db);
        Assert.Equal(offerIds[q.Id], canonical[g.Value]);

        var thirdSummary = await job.RunAsync(CancellationToken.None);

        Assert.Equal(after, await GroupsByRawAsync(db));
        Assert.Equal(new DeduplicationRunSummary(0, 0, 0, 0), thirdSummary);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhenTheReExtractedBridgeStaysWithTheLowestRemainingHolderThatSideKeepsTheId()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var p = await SeedRawAsync(db, "p");
        var r = await SeedRawAsync(db, "r");
        var q = await SeedRawAsync(db, "q", p.Url);
        await ExtractAsync(
            db,
            (p, "Acme", "Developer", ["Warszawa"]),
            (r, "Acme", "Developer", ["Warszawa"]),
            (q, "Globex", "Tester", ["Gdańsk"]));
        await using var services = BuildServices(db);
        var job = services.GetRequiredService<IDeduplicationJob>();
        await job.RunAsync(CancellationToken.None);
        var g = (await GroupsByRawAsync(db))[p.Id];

        // P loses its URL link to Q but keeps its company/title/locations link to R.
        var updatedP = await ReingestAsync(db, p, $"https://example.test/offers/{p.ExternalId}/v2");
        await ExtractAsync(db, (updatedP, "Acme", "Developer", ["Warszawa"]));
        var offerIds = await OfferIdsByRawAsync(db);
        Assert.True(offerIds[p.Id] < offerIds[r.Id] && offerIds[r.Id] < offerIds[q.Id]);
        var reset = await GroupsByRawAsync(db);
        Assert.NotNull(g);
        Assert.Null(reset[p.Id]);
        Assert.All(new[] { q, r }, s => Assert.Equal(g, reset[s.Id]));

        var summary = await job.RunAsync(CancellationToken.None);

        var after = await GroupsByRawAsync(db);
        Assert.Equal(g, after[p.Id]);
        Assert.Equal(g, after[r.Id]);
        Assert.NotNull(after[q.Id]);
        Assert.NotEqual(g, after[q.Id]);
        var canonical = await CanonicalOffersAsync(db);
        Assert.Equal(offerIds[p.Id], canonical[g.Value]);
        Assert.Equal(new DeduplicationRunSummary(2, 1, 0, 1), summary);

        var thirdSummary = await job.RunAsync(CancellationToken.None);

        Assert.Equal(after, await GroupsByRawAsync(db));
        Assert.Equal(new DeduplicationRunSummary(0, 0, 0, 0), thirdSummary);
    }

    // ---- AC13: summary, log and span without offer text --------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRunLogsItsCountsAndEmitsASpanWithoutAnyOfferText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var marker = $"mark{Guid.NewGuid():N}";
        await AddOfferAsync(db, "board-a", "1", $"https://board-a.test/offers/{marker}-url", $"{marker}-company", $"{marker}-title", [$"{marker}-location"]);
        await AddOfferAsync(db, "board-b", "1", $"https://board-b.test/offers/{marker}-url", $"{marker}-company", $"{marker}-title", [$"{marker}-location"]);
        await AddOfferAsync(db, "board-a", "2", $"https://board-a.test/offers/{marker}-other", $"{marker}-company", $"{marker}-other", []);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var services = BuildServices(db, logs, spans);
        _ = services.GetRequiredService<TracerProvider>();

        // Other test classes run dedup jobs in parallel and tracer providers listen process-wide, so this run's
        // span is told apart by the trace of a sampled root activity the test starts around it.
        DeduplicationRunSummary summary;
        ActivityTraceId traceId;
        using (var root = new Activity("test-root") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.Start())
        {
            traceId = root.TraceId;
            summary = await services.GetRequiredService<IDeduplicationJob>().RunAsync(CancellationToken.None);
        }

        await spans.WaitForAsync(s => s.Activity.OperationName == "deduplication.run" && s.Activity.TraceId == traceId);

        Assert.Equal(new DeduplicationRunSummary(3, 2, 0, 0), summary);
        var info = Assert.Single(logs.Entries, e => e.Level == LogLevel.Information && e.Category == typeof(DeduplicationJob).FullName);
        var state = info.State.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal((3, 2, 0, 0), (state["OffersAssigned"], state["GroupsCreated"], state["GroupsMerged"], state["GroupsSplit"]));
        var span = Assert.Single(spans.Spans, s => s.Activity.OperationName == "deduplication.run" && s.Activity.TraceId == traceId);
        Assert.Equal("3", span.Tag("jobradar.deduplication.offers_assigned"));
        Assert.Equal("2", span.Tag("jobradar.deduplication.groups_created"));

        Assert.All(logs.Entries, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal)));
        foreach (var captured in spans.Spans)
        {
            var activity = captured.Activity;
            var texts = new List<string> { activity.DisplayName, activity.StatusDescription ?? string.Empty };
            texts.AddRange(activity.TagObjects.Select(t => $"{t.Key}={t.Value}"));
            foreach (var activityEvent in activity.Events)
            {
                texts.Add(activityEvent.Name);
                texts.AddRange(activityEvent.Tags.Select(t => $"{t.Key}={t.Value}"));
            }

            Assert.All(texts, text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private sealed record SeededRaw(long Id, string ExternalId, string Marker, string Url, string Payload);

    private static ServiceProvider BuildServices(string connectionString, CollectingLoggerProvider? logs = null, InMemorySpans? spans = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        if (spans is not null)
        {
            services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(JobRadarActivitySources.Name));
            spans.AttachTo(services);
        }

        // Pass 2 sees mutually orthogonal vectors, so only exact keys link offers here.
        services.AddSingleton(new LlmOptions { Embeddings = new LlmModelOptions { Model = "fake/embed-a" } });
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ScriptedEmbeddingGenerator());
        services.AddJobRadarDeduplication(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Saves a raw offer and its normalized offer directly, the way the storage tests do; returns the offer id.</summary>
    private static async Task<long> AddOfferAsync(string connectionString, string source, string externalId, string url, string? company, string title, string[] locations)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var payload = $"Made-up offer for tests {Guid.NewGuid():N}";
        var raw = new RawOffer(source, externalId, DateTimeOffset.UtcNow, payload, Hash(payload));
        await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
        var offer = new Offer(title, url, raw.Id) { Company = company, Locations = locations.ToList() };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        return offer.Id;
    }

    /// <summary>Saves a synthetic raw offer whose payload carries a unique marker and its URL.</summary>
    private static async Task<SeededRaw> SeedRawAsync(string connectionString, string label, string? url = null)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        return await SaveRawAsync(connectionString, externalId, url ?? $"https://example.test/offers/{externalId}");
    }

    /// <summary>Saves new content under the same raw offer, as ingestion does when an offer changes.</summary>
    private static async Task<SeededRaw> ReingestAsync(string connectionString, SeededRaw raw, string newUrl)
    {
        var saved = await SaveRawAsync(connectionString, raw.ExternalId, newUrl);
        Assert.Equal(raw.Id, saved.Id);
        return saved;
    }

    private static async Task<SeededRaw> SaveRawAsync(string connectionString, string externalId, string url)
    {
        var marker = $"marker-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{externalId}}", "url": "{{url}}", "content": "Made-up offer for tests {{marker}}." }""";
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer("fixture", externalId, DateTimeOffset.UtcNow, payload, Hash(payload));
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        return new SeededRaw(raw.Id, externalId, marker, url, payload);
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

    private static async Task<Dictionary<Guid, long>> CanonicalOffersAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await DedupGroupQueries.CanonicalOffers(context).ToDictionaryAsync(o => o.DedupGroupId ?? Guid.Empty, o => o.Id);
    }

    /// <summary>
    /// Every column of every offer and salary range row, with each row's version (<c>xmin</c>), so that even an
    /// UPDATE writing back the same values shows up as a change.
    /// </summary>
    private static async Task<List<string>> OffersSnapshotAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'offer ' || o.xmin::text || ' ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || r.xmin::text || ' ' || to_jsonb(r)::text FROM offer_salary_ranges r
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(7, rows.Count);
        return rows;
    }
}
