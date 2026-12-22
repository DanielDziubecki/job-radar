using System.Security.Cryptography;
using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Market;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Market;

/// <summary>
/// The SQL market aggregates (#128) against a real migrated Postgres database seeded with a synthetic archive:
/// counts, salary percentiles, top skills and the monthly skill trend, every result against hand-computed values.
/// </summary>
public sealed class MarketAggregatesTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly DateOnly November1 = new(2026, 11, 1);
    private static readonly DateOnly November30 = new(2026, 11, 30);

    // ---- AC1: the archive is canonical, successfully extracted offers, ungrouped ones included ----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CountWithEmptyFiltersCountsCanonicalSucceededOffersIncludingTheUngroupedOne()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedCountArchiveAsync(db);

        await using var context = PostgresContainerFixture.NewContext(db);
        var result = await new MarketAggregates(context).CountOffersAsync(new OfferSearchFilters());

        // dup-low, ungrouped, junior-b2b and range-only-b2b; dup-high and failed are left out.
        Assert.Equal((4, 4), (result.Count, result.SampleSize));

        // dup-high carries filter values no canonical offer has: selecting the higher id would match them.
        var aggregates = new MarketAggregates(context);
        Assert.Equal(0, (await aggregates.CountOffersAsync(new OfferSearchFilters(seniorities: ["lead"]))).Count);
        Assert.Equal(0, (await aggregates.CountOffersAsync(new OfferSearchFilters(locations: ["Gdańsk"]))).Count);
    }

    // ---- AC2: filters narrow the count, and combine with AND --------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SingleFiltersAndTheirCombinationsCountTheHandComputedOffers()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedCountArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);

        var b2b = new OfferSearchFilters(contractTypes: ["B2B"]);
        var senior = new OfferSearchFilters(seniorities: ["senior"]);
        var november = new OfferSearchFilters(postedFrom: November1, postedTo: November30);
        var warsaw = new OfferSearchFilters(locations: ["Warszawa"]);

        var unfiltered = await aggregates.CountOffersAsync(new OfferSearchFilters());
        var b2bCount = await aggregates.CountOffersAsync(b2b);
        var seniorCount = await aggregates.CountOffersAsync(senior);
        var novemberCount = await aggregates.CountOffersAsync(november);

        // B2B matches dup-low and junior-b2b by contract list, range-only-b2b by its salary range.
        Assert.Equal(3, b2bCount.Count);
        Assert.Equal(1, seniorCount.Count);
        Assert.Equal(2, novemberCount.Count);
        Assert.Equal(2, (await aggregates.CountOffersAsync(warsaw)).Count);

        var b2bSenior = await aggregates.CountOffersAsync(new OfferSearchFilters(contractTypes: ["B2B"], seniorities: ["senior"]));
        var b2bNovember = await aggregates.CountOffersAsync(new OfferSearchFilters(postedFrom: November1, postedTo: November30, contractTypes: ["B2B"]));
        var seniorNovember = await aggregates.CountOffersAsync(new OfferSearchFilters(postedFrom: November1, postedTo: November30, seniorities: ["senior"]));
        var allThree = await aggregates.CountOffersAsync(new OfferSearchFilters(postedFrom: November1, postedTo: November30, contractTypes: ["B2B"], seniorities: ["senior"]));

        Assert.Equal(1, b2bSenior.Count);
        Assert.Equal(1, b2bNovember.Count);
        Assert.Equal(1, seniorNovember.Count);
        Assert.Equal(1, allThree.Count);

        Assert.True(b2bCount.Count <= unfiltered.Count);
        Assert.True(seniorCount.Count <= unfiltered.Count);
        Assert.True(novemberCount.Count <= unfiltered.Count);
        Assert.True(allThree.Count <= b2bCount.Count);
        Assert.True(allThree.Count <= seniorCount.Count);
        Assert.True(allThree.Count <= novemberCount.Count);
        Assert.Equal(allThree.Count, allThree.SampleSize);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FilterValuesAreMatchedLiterallySoSqlWildcardsMatchNoOffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedCountArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);

        // "sen%" and "B2_" are literal labels, not LIKE patterns: no offer carries them.
        Assert.Equal(0, (await aggregates.CountOffersAsync(new OfferSearchFilters(seniorities: ["sen%"]))).Count);
        Assert.Equal(0, (await aggregates.CountOffersAsync(new OfferSearchFilters(contractTypes: ["B2_"]))).Count);
        Assert.Equal(0, (await aggregates.CountOffersAsync(new OfferSearchFilters(locations: ["Warszaw_"]))).Count);
    }

    // ---- AC3, AC4: percentiles per (contract, currency, period), never mixed -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SalaryPercentilesMatchHandComputedPercentileContPerGroupWithPerOfferSampleSizes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedPercentileArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await new MarketAggregates(context).SalaryPercentilesAsync(new OfferSearchFilters());

        // Groups ordered by contract, currency, period; contract labels folded to lower case.
        Assert.Equal(4, result.Groups.Count);
        AssertGroup(result.Groups[0], "b2b", "EUR", SalaryPeriod.Month, 5000m, 5000m, 5000m, 1);
        // Per-offer values 120, 160 (null Max) and 225 (two ranges averaged): p25 140, p50 160, p75 192.5.
        AssertGroup(result.Groups[1], "b2b", "PLN", SalaryPeriod.Hour, 140m, 160m, 192.5m, 3);
        AssertGroup(result.Groups[2], "b2b", "PLN", SalaryPeriod.Month, 23000m, 23000m, 23000m, 1);
        // "uop" and "UoP" share one group: both offers value 100.
        AssertGroup(result.Groups[3], "uop", "PLN", SalaryPeriod.Hour, 100m, 100m, 100m, 2);
        Assert.Equal(7, result.SampleSize);
    }

    // ---- AC5: the salary floor narrows the count and the percentile inputs ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutASalaryFloorTheCountIncludesOffersWithoutSalaryButNoSalaryGroupDoes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedFloorArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);

        var count = await aggregates.CountOffersAsync(new OfferSearchFilters());
        var percentiles = await aggregates.SalaryPercentilesAsync(new OfferSearchFilters());

        Assert.Equal((6, 6), (count.Count, count.SampleSize));
        Assert.Equal(3, percentiles.Groups.Count);
        // A 200, B 110, C 90, D (200+110)/2=155: p25 105, p50 132.5, p75 166.25 over four offers.
        AssertGroup(percentiles.Groups[0], "b2b", "PLN", SalaryPeriod.Hour, 105m, 132.5m, 166.25m, 4);
        AssertGroup(percentiles.Groups[1], "uop", "PLN", SalaryPeriod.Hour, 200m, 200m, 200m, 1);
        AssertGroup(percentiles.Groups[2], "uop", "PLN", SalaryPeriod.Month, 22000m, 22000m, 22000m, 1);
        // N1 and N2 have no salary: they are in the count but in no group's sample.
        Assert.Equal(4, percentiles.SampleSize);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AB2bPlnHourFloorKeepsOnlyQualifyingOffersAndOnlyTheirQualifyingRanges()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedFloorArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);
        var filters = new OfferSearchFilters(
            contractTypes: ["B2B"],
            salaryFloor: new SalaryFloor(150m, "PLN", SalaryPeriod.Hour));

        var count = await aggregates.CountOffersAsync(filters);
        var percentiles = await aggregates.SalaryPercentilesAsync(filters);

        // Only A and D qualify: B is below the floor, C's qualifying range is UoP, N1/N2 have no salary.
        Assert.Equal((2, 2), (count.Count, count.SampleSize));
        var group = Assert.Single(percentiles.Groups);
        // D's below-floor B2B range (110) and its UoP month range stay out: A 200 and D 200 only.
        AssertGroup(group, "b2b", "PLN", SalaryPeriod.Hour, 200m, 200m, 200m, 2);
        Assert.Equal(2, percentiles.SampleSize);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ContractLabelsDifferingOnlyByCaseShareOneGroupUnderAFloorWhicheverCaseTheFilterUses()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedMixedCaseFloorArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);
        var floor = new SalaryFloor(150m, "PLN", SalaryPeriod.Hour);

        foreach (var label in new[] { "b2b", "B2B" })
        {
            var filters = new OfferSearchFilters(contractTypes: [label], salaryFloor: floor);

            var count = await aggregates.CountOffersAsync(filters);
            var percentiles = await aggregates.SalaryPercentilesAsync(filters);

            // "B2B" 200 and "b2b" 160 qualify; the "B2B" 100 offer is below the floor and in neither result.
            Assert.Equal((2, 2), (count.Count, count.SampleSize));
            var group = Assert.Single(percentiles.Groups);
            AssertGroup(group, "b2b", "PLN", SalaryPeriod.Hour, 170m, 180m, 190m, 2);
            Assert.Equal(2, percentiles.SampleSize);
        }
    }

    // ---- AC6: an incomplete salary floor is rejected, naming the missing part ---------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFloorWithAnUndefinedPeriodValueThrowsArgumentExceptionNamingPeriodOnEveryAggregate()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);
        var filters = new OfferSearchFilters(salaryFloor: new SalaryFloor(100m, "PLN", (SalaryPeriod)99));

        foreach (var call in Calls(aggregates))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => call(filters));
            Assert.Contains("period", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void AFloorWithoutCurrencyCannotBeConstructedAndThrowsNamingCurrency()
    {
        // The typed boundary refuses a floor with an amount but no currency before any aggregate sees it;
        // the tools' JSON binding refuses the same omission (MarketAggregateToolsTests).
        var error = Assert.ThrowsAny<ArgumentException>(() => new SalaryFloor(100m, " ", SalaryPeriod.Hour));
        Assert.Contains("currency", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- AC7: top skills, once per offer, case-folded, ordered and limited ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TopSkillsCountOncePerOfferAcrossBothListsFoldCaseAndOrderByCountThenName()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedSkillArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await new MarketAggregates(context).TopSkillsAsync(new OfferSearchFilters());

        Assert.Equal(4, result.Skills.Count);
        Assert.Equal(("C#", 2), (result.Skills[0].Name, result.Skills[0].Count));
        // "Python" and "python" fold together; the tie in spellings breaks to the ordinal-first "Python".
        Assert.Equal(("Python", 2), (result.Skills[1].Name, result.Skills[1].Count));
        Assert.Equal(("Go", 1), (result.Skills[2].Name, result.Skills[2].Count));
        Assert.Equal(("LangGraph", 1), (result.Skills[3].Name, result.Skills[3].Count));
        Assert.Equal(4, result.SampleSize);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TopSkillsHonorsTheLimitAndClampsItToBetween1And50()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedSkillArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);

        var two = await aggregates.TopSkillsAsync(new OfferSearchFilters(), limit: 2);
        Assert.Equal(2, two.Skills.Count);
        Assert.Equal(["C#", "Python"], two.Skills.Select(s => s.Name));

        var clampedLow = await aggregates.TopSkillsAsync(new OfferSearchFilters(), limit: 0);
        Assert.Single(clampedLow.Skills);
        Assert.Equal("C#", clampedLow.Skills[0].Name);

        var clampedHigh = await aggregates.TopSkillsAsync(new OfferSearchFilters(), limit: 999);
        Assert.Equal(4, clampedHigh.Skills.Count);
    }

    // ---- AC8: the monthly skill trend fills empty months and reports undated offers ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SkillTrendCountsPerMonthFillsTheEmptyMiddleMonthAndReportsTheUndatedOffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedTrendArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);

        var result = await aggregates.SkillTrendAsync("Python", new OfferSearchFilters());

        Assert.Equal(3, result.Months.Count);
        AssertMonth(result.Months[0], new DateOnly(2026, 11, 1), 1, 2);
        AssertMonth(result.Months[1], new DateOnly(2026, 12, 1), 0, 0);
        AssertMonth(result.Months[2], new DateOnly(2027, 1, 1), 1, 2);
        Assert.Equal(1, result.UndatedOffersExcluded);
        Assert.Equal(4, result.SampleSize);

        var folded = await aggregates.SkillTrendAsync("python", new OfferSearchFilters());
        Assert.Equal(result.Months, folded.Months);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SkillTrendWithAPostedFromFilterStartsAtThatMonthAndDropsUndatedOffers()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedTrendArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);

        var result = await new MarketAggregates(context).SkillTrendAsync(
            "Python", new OfferSearchFilters(postedFrom: new DateOnly(2026, 12, 1)));

        Assert.Equal(2, result.Months.Count);
        AssertMonth(result.Months[0], new DateOnly(2026, 12, 1), 0, 0);
        AssertMonth(result.Months[1], new DateOnly(2027, 1, 1), 1, 2);
        Assert.Equal(0, result.UndatedOffersExcluded);
        Assert.Equal(2, result.SampleSize);
    }

    // ---- AC9: filters that match nothing give zero results, not errors ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FiltersMatchingNoOfferGiveZeroOrEmptyResultsWithSampleSizeZeroOnEveryAggregate()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedCountArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);
        var filters = new OfferSearchFilters(seniorities: ["no-such-seniority"]);

        var count = await aggregates.CountOffersAsync(filters);
        var percentiles = await aggregates.SalaryPercentilesAsync(filters);
        var skills = await aggregates.TopSkillsAsync(filters);
        var trend = await aggregates.SkillTrendAsync("Python", filters);

        Assert.Equal((0, 0), (count.Count, count.SampleSize));
        Assert.Empty(percentiles.Groups);
        Assert.Equal(0, percentiles.SampleSize);
        Assert.Empty(skills.Skills);
        Assert.Equal(0, skills.SampleSize);
        Assert.Empty(trend.Months);
        Assert.Equal(0, trend.UndatedOffersExcluded);
        Assert.Equal(0, trend.SampleSize);
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private static IEnumerable<Func<OfferSearchFilters, Task>> Calls(MarketAggregates aggregates)
    {
        yield return f => aggregates.CountOffersAsync(f);
        yield return f => aggregates.SalaryPercentilesAsync(f);
        yield return f => aggregates.TopSkillsAsync(f);
        yield return f => aggregates.SkillTrendAsync("Python", f);
    }

    private static void AssertGroup(SalaryPercentileGroup group, string contractType, string currency, SalaryPeriod period, decimal p25, decimal p50, decimal p75, int sampleSize)
    {
        Assert.Equal((contractType, currency, period), (group.ContractType, group.Currency, group.Period));
        Assert.Equal((p25, p50, p75), (group.P25, group.P50, group.P75));
        Assert.Equal(sampleSize, group.SampleSize);
    }

    private static void AssertMonth(SkillMonthCount month, DateOnly firstDay, int count, int sampleSize) =>
        Assert.Equal((firstDay, count, sampleSize), (month.Month, month.Count, month.SampleSize));

    /// <summary>
    /// Six raw offers: two in one dedup group (the higher id is not canonical and carries distinct filter values,
    /// "lead" in Gdańsk, so selecting it would be visible), one ungrouped, one kept in offers whose current
    /// extraction Failed, one junior B2B in December, and one undated offer whose B2B contract shows only in its
    /// salary range. Canonical and succeeded: dup-low, ungrouped, junior-b2b, range-only-b2b.
    /// </summary>
    private static async Task SeedCountArchiveAsync(string db)
    {
        var group = Guid.NewGuid();
        await SeedOfferAsync(db, "dup-low", raw => new Offer("Dup low", "https://example.test/dup-low", raw)
        {
            DedupGroupId = group,
            Seniority = "senior",
            ContractTypes = ["B2B"],
            Locations = ["Warszawa"],
            PostedDate = new DateOnly(2026, 11, 10),
            SalaryRanges = [new SalaryRange("B2B", 100m, 140m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "dup-high", raw => new Offer("Dup high", "https://example.test/dup-high", raw)
        {
            DedupGroupId = group,
            Seniority = "lead",
            ContractTypes = ["B2B"],
            Locations = ["Gdańsk"],
            PostedDate = new DateOnly(2026, 11, 12),
            SalaryRanges = [new SalaryRange("B2B", 100m, 140m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "ungrouped", raw => new Offer("Ungrouped", "https://example.test/ungrouped", raw)
        {
            Seniority = "mid",
            ContractTypes = ["UoP"],
            Locations = ["Kraków"],
            PostedDate = new DateOnly(2026, 11, 20),
            SalaryRanges = [new SalaryRange("UoP", 15000m, 18000m, "PLN", SalaryPeriod.Month)],
        });
        await SeedOfferAsync(db, "failed", raw => new Offer("Failed", "https://example.test/failed", raw)
        {
            Seniority = "senior",
            ContractTypes = ["B2B"],
            PostedDate = new DateOnly(2026, 11, 15),
        }, ExtractionStatus.Failed);
        await SeedOfferAsync(db, "junior-b2b", raw => new Offer("Junior B2B", "https://example.test/junior-b2b", raw)
        {
            Seniority = "junior",
            ContractTypes = ["B2B"],
            Locations = ["Warszawa"],
            PostedDate = new DateOnly(2026, 12, 5),
            SalaryRanges = [new SalaryRange("B2B", 120m, 160m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "range-only-b2b", raw => new Offer("Range only", "https://example.test/range-only", raw)
        {
            Seniority = "mid",
            SalaryRanges = [new SalaryRange("B2B", 90m, 110m, "PLN", SalaryPeriod.Hour)],
        });
    }

    /// <summary>
    /// Seven offers with hand-computed per-offer values: B2B PLN Hour 120, 160 (null Max) and 225 (two ranges
    /// averaged); "uop"/"UoP" PLN Hour 100 each; B2B PLN Month 23000; B2B EUR Month 5000.
    /// </summary>
    private static async Task SeedPercentileArchiveAsync(string db)
    {
        await SeedOfferAsync(db, "p1", raw => new Offer("P1", "https://example.test/p1", raw)
        {
            PostedDate = new DateOnly(2026, 11, 1),
            SalaryRanges = [new SalaryRange("B2B", 100m, 140m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "p2", raw => new Offer("P2", "https://example.test/p2", raw)
        {
            PostedDate = new DateOnly(2026, 11, 2),
            SalaryRanges = [new SalaryRange("B2B", 160m, null, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "p3", raw => new Offer("P3", "https://example.test/p3", raw)
        {
            PostedDate = new DateOnly(2026, 11, 3),
            SalaryRanges =
            [
                new SalaryRange("B2B", 180m, 220m, "PLN", SalaryPeriod.Hour),
                new SalaryRange("B2B", 240m, 260m, "PLN", SalaryPeriod.Hour),
            ],
        });
        await SeedOfferAsync(db, "p4", raw => new Offer("P4", "https://example.test/p4", raw)
        {
            PostedDate = new DateOnly(2026, 11, 4),
            SalaryRanges = [new SalaryRange("uop", 90m, 110m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "p5", raw => new Offer("P5", "https://example.test/p5", raw)
        {
            PostedDate = new DateOnly(2026, 11, 5),
            SalaryRanges = [new SalaryRange("UoP", 80m, 120m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "p6", raw => new Offer("P6", "https://example.test/p6", raw)
        {
            PostedDate = new DateOnly(2026, 11, 6),
            SalaryRanges = [new SalaryRange("B2B", 20000m, 26000m, "PLN", SalaryPeriod.Month)],
        });
        await SeedOfferAsync(db, "p7", raw => new Offer("P7", "https://example.test/p7", raw)
        {
            PostedDate = new DateOnly(2026, 11, 7),
            SalaryRanges = [new SalaryRange("B2B", 4000m, 6000m, "EUR", SalaryPeriod.Month)],
        });
    }

    /// <summary>
    /// Offers A (B2B 200), B (B2B 110 only), C (UoP Hour 200 and B2B Hour 90), D (B2B Hour 200, B2B Hour 110 and
    /// UoP Month 22000) and N1/N2 without salary. The floor under test is 150 PLN per Hour on B2B.
    /// </summary>
    private static async Task SeedFloorArchiveAsync(string db)
    {
        await SeedOfferAsync(db, "floor-a", raw => new Offer("A", "https://example.test/a", raw)
        {
            SalaryRanges = [new SalaryRange("B2B", 180m, 220m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "floor-b", raw => new Offer("B", "https://example.test/b", raw)
        {
            SalaryRanges = [new SalaryRange("B2B", 100m, 120m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "floor-c", raw => new Offer("C", "https://example.test/c", raw)
        {
            SalaryRanges =
            [
                new SalaryRange("UoP", 180m, 220m, "PLN", SalaryPeriod.Hour),
                new SalaryRange("B2B", 80m, 100m, "PLN", SalaryPeriod.Hour),
            ],
        });
        await SeedOfferAsync(db, "floor-d", raw => new Offer("D", "https://example.test/d", raw)
        {
            SalaryRanges =
            [
                new SalaryRange("B2B", 190m, 210m, "PLN", SalaryPeriod.Hour),
                new SalaryRange("B2B", 100m, 120m, "PLN", SalaryPeriod.Hour),
                new SalaryRange("UoP", 20000m, 24000m, "PLN", SalaryPeriod.Month),
            ],
        });
        await SeedOfferAsync(db, "floor-n1", raw => new Offer("N1", "https://example.test/n1", raw));
        await SeedOfferAsync(db, "floor-n2", raw => new Offer("N2", "https://example.test/n2", raw));
    }

    /// <summary>
    /// Three B2B PLN Hour offers whose labels differ only by case: "B2B" midpoint 200, "b2b" midpoint 160 and a
    /// "B2B" midpoint 100 below the 150 PLN per Hour floor under test.
    /// </summary>
    private static async Task SeedMixedCaseFloorArchiveAsync(string db)
    {
        await SeedOfferAsync(db, "case-upper", raw => new Offer("Upper", "https://example.test/upper", raw)
        {
            SalaryRanges = [new SalaryRange("B2B", 190m, 210m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "case-lower", raw => new Offer("Lower", "https://example.test/lower", raw)
        {
            SalaryRanges = [new SalaryRange("b2b", 150m, 170m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "case-below", raw => new Offer("Below", "https://example.test/below", raw)
        {
            SalaryRanges = [new SalaryRange("B2B", 90m, 110m, "PLN", SalaryPeriod.Hour)],
        });
    }

    /// <summary>
    /// Four offers: S1 required Python and C#, nice python; S2 required Python, nice LangGraph; S3 C# in both
    /// lists; S4 a padded "  Go  ". Offer counts: C# 2, Python 2, Go 1, LangGraph 1.
    /// </summary>
    private static async Task SeedSkillArchiveAsync(string db)
    {
        await SeedOfferAsync(db, "s1", raw => new Offer("S1", "https://example.test/s1", raw)
        {
            RequiredSkills = ["Python", "C#"],
            NiceToHaveSkills = ["python"],
        });
        await SeedOfferAsync(db, "s2", raw => new Offer("S2", "https://example.test/s2", raw)
        {
            RequiredSkills = ["Python"],
            NiceToHaveSkills = ["LangGraph"],
        });
        await SeedOfferAsync(db, "s3", raw => new Offer("S3", "https://example.test/s3", raw)
        {
            RequiredSkills = ["C#"],
            NiceToHaveSkills = ["C#"],
        });
        await SeedOfferAsync(db, "s4", raw => new Offer("S4", "https://example.test/s4", raw)
        {
            RequiredSkills = ["  Go  "],
        });
    }

    /// <summary>
    /// Five offers: November 2026 with Python (T1) and C# (T2), no December offers, January 2027 with Python (T3)
    /// and Go (T4), plus one undated offer listing Python (T5).
    /// </summary>
    private static async Task SeedTrendArchiveAsync(string db)
    {
        await SeedOfferAsync(db, "t1", raw => new Offer("T1", "https://example.test/t1", raw)
        {
            PostedDate = new DateOnly(2026, 11, 5),
            RequiredSkills = ["Python"],
        });
        await SeedOfferAsync(db, "t2", raw => new Offer("T2", "https://example.test/t2", raw)
        {
            PostedDate = new DateOnly(2026, 11, 20),
            RequiredSkills = ["C#"],
        });
        await SeedOfferAsync(db, "t3", raw => new Offer("T3", "https://example.test/t3", raw)
        {
            PostedDate = new DateOnly(2027, 1, 10),
            RequiredSkills = ["Python"],
        });
        await SeedOfferAsync(db, "t4", raw => new Offer("T4", "https://example.test/t4", raw)
        {
            PostedDate = new DateOnly(2027, 1, 15),
            RequiredSkills = ["Go"],
        });
        await SeedOfferAsync(db, "t5", raw => new Offer("T5", "https://example.test/t5", raw)
        {
            RequiredSkills = ["Python"],
        });
    }

    /// <summary>Saves one raw offer, its normalized offer and the extraction outcome for the current content hash.</summary>
    private static async Task<long> SeedOfferAsync(string db, string label, Func<long, Offer> build, ExtractionStatus status = ExtractionStatus.Succeeded)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(label)));
        await using var context = PostgresContainerFixture.NewContext(db);
        var raw = new RawOffer("fixture", $"{label}-{Guid.NewGuid():N}", DateTimeOffset.UtcNow, "{}", hash);
        await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
        var offer = build(raw.Id);
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(
            raw.Id, hash, status, 1, status == ExtractionStatus.Failed ? "invalid_output" : null, null, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
        return offer.Id;
    }
}
