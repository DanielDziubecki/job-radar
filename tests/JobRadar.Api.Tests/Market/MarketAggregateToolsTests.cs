using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Market;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace JobRadar.Api.Tests.Market;

/// <summary>
/// The market aggregates exposed as AIFunction tools (#128 AC10): each tool carries a name, a description and a
/// parameter schema, and invoking it with JSON arguments returns the direct call's numbers. SQL text in a filter
/// value is matched as a literal.
/// </summary>
public sealed class MarketAggregateToolsTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachToolHasNameDescriptionAndSchemaAndReturnsTheDirectCallsNumbers()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedToolsArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);
        var tools = MarketAggregateTools.CreateTools(aggregates);

        Assert.Equal(4, tools.Count);
        Assert.Equal(["count_offers", "salary_percentiles", "skill_trend", "top_skills"], tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal));
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.Equal(JsonValueKind.Object, tool.JsonSchema.ValueKind);
            Assert.True(tool.JsonSchema.GetProperty("properties").TryGetProperty("filters", out var filtersSchema));
            // The floor keeps its full shape in the schema even though a custom converter binds it.
            var floorSchema = filtersSchema.GetProperty("properties").GetProperty("salaryFloor");
            Assert.True(floorSchema.GetProperty("properties").TryGetProperty("amount", out _));
            Assert.True(floorSchema.GetProperty("properties").TryGetProperty("currency", out _));
            Assert.True(floorSchema.GetProperty("properties").TryGetProperty("period", out _));
        }

        var filters = new OfferSearchFilters();
        var countTool = tools.Single(t => t.Name == "count_offers");
        var percentilesTool = tools.Single(t => t.Name == "salary_percentiles");
        var skillsTool = tools.Single(t => t.Name == "top_skills");
        var trendTool = tools.Single(t => t.Name == "skill_trend");
        Assert.True(skillsTool.JsonSchema.GetProperty("properties").TryGetProperty("limit", out _));
        Assert.True(trendTool.JsonSchema.GetProperty("properties").TryGetProperty("skill", out _));

        var count = await InvokeAsync<OfferCountResult>(countTool, Filters(countTool, filters));
        Assert.Equivalent(await aggregates.CountOffersAsync(filters), count);
        Assert.Equal(3, count.Count);

        var percentiles = await InvokeAsync<SalaryPercentilesResult>(percentilesTool, Filters(percentilesTool, filters));
        Assert.Equivalent(await aggregates.SalaryPercentilesAsync(filters), percentiles);
        Assert.Equal(2, percentiles.Groups.Count);

        var skills = await InvokeAsync<TopSkillsResult>(skillsTool, new AIFunctionArguments
        {
            ["filters"] = JsonSerializer.SerializeToElement(filters, skillsTool.JsonSerializerOptions),
            ["limit"] = 2,
        });
        Assert.Equivalent(await aggregates.TopSkillsAsync(filters, limit: 2), skills);
        Assert.Equal(("Python", 3), (skills.Skills[0].Name, skills.Skills[0].Count));

        var trend = await InvokeAsync<SkillTrendResult>(trendTool, new AIFunctionArguments
        {
            ["filters"] = JsonSerializer.SerializeToElement(filters, trendTool.JsonSerializerOptions),
            ["skill"] = "Python",
        });
        Assert.Equivalent(await aggregates.SkillTrendAsync("Python", filters), trend);
        Assert.Equal(1, trend.UndatedOffersExcluded);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachToolHonorsNonEmptyJsonFiltersAndReturnsTheFilteredDirectCallsNumbers()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedToolsArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var aggregates = new MarketAggregates(context);
        var tools = MarketAggregateTools.CreateTools(aggregates);
        // Only Tool A (senior B2B in Warsaw, posted in November) matches; Tool B and the undated Tool C drop out.
        var filters = new OfferSearchFilters(
            postedFrom: new DateOnly(2026, 11, 1),
            postedTo: new DateOnly(2026, 11, 30),
            contractTypes: ["B2B"],
            seniorities: ["senior"],
            locations: ["Warszawa"]);

        var countTool = tools.Single(t => t.Name == "count_offers");
        var percentilesTool = tools.Single(t => t.Name == "salary_percentiles");
        var skillsTool = tools.Single(t => t.Name == "top_skills");
        var trendTool = tools.Single(t => t.Name == "skill_trend");

        var count = await InvokeAsync<OfferCountResult>(countTool, Filters(countTool, filters));
        Assert.Equivalent(await aggregates.CountOffersAsync(filters), count);
        Assert.Equal((1, 1), (count.Count, count.SampleSize));

        var percentiles = await InvokeAsync<SalaryPercentilesResult>(percentilesTool, Filters(percentilesTool, filters));
        Assert.Equivalent(await aggregates.SalaryPercentilesAsync(filters), percentiles);
        var group = Assert.Single(percentiles.Groups);
        Assert.Equal(("b2b", "PLN", SalaryPeriod.Hour, 200m, 200m, 200m, 1),
            (group.ContractType, group.Currency, group.Period, group.P25, group.P50, group.P75, group.SampleSize));

        var skills = await InvokeAsync<TopSkillsResult>(skillsTool, new AIFunctionArguments
        {
            ["filters"] = JsonSerializer.SerializeToElement(filters, skillsTool.JsonSerializerOptions),
            ["limit"] = 2,
        });
        Assert.Equivalent(await aggregates.TopSkillsAsync(filters, limit: 2), skills);
        Assert.Equal(("Python", 1), (skills.Skills[0].Name, skills.Skills[0].Count));
        Assert.Equal(1, skills.SampleSize);

        var trend = await InvokeAsync<SkillTrendResult>(trendTool, new AIFunctionArguments
        {
            ["filters"] = JsonSerializer.SerializeToElement(filters, trendTool.JsonSerializerOptions),
            ["skill"] = "Python",
        });
        Assert.Equivalent(await aggregates.SkillTrendAsync("Python", filters), trend);
        var month = Assert.Single(trend.Months);
        Assert.Equal((new DateOnly(2026, 11, 1), 1, 1), (month.Month, month.Count, month.SampleSize));
        Assert.Equal((0, 1), (trend.UndatedOffersExcluded, trend.SampleSize));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachToolRejectsAFloorMissingItsPeriodNamingPeriod()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(db);
        var tools = MarketAggregateTools.CreateTools(new MarketAggregates(context));
        // A floor with an amount and a currency but no period: it must not bind as the default Hour.
        var filters = JsonDocument.Parse("""{"salaryFloor":{"amount":100,"currency":"PLN"}}""").RootElement;

        foreach (var tool in tools)
        {
            var error = await Assert.ThrowsAnyAsync<ArgumentException>(async () => await tool.InvokeAsync(ToolArguments(tool, filters)));
            Assert.Contains("period", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachToolRejectsAFloorMissingItsCurrencyNamingCurrency()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(db);
        var tools = MarketAggregateTools.CreateTools(new MarketAggregates(context));
        var filters = JsonDocument.Parse("""{"salaryFloor":{"amount":100,"period":"Hour"}}""").RootElement;

        foreach (var tool in tools)
        {
            var error = await Assert.ThrowsAnyAsync<ArgumentException>(async () => await tool.InvokeAsync(ToolArguments(tool, filters)));
            Assert.Contains("currency", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALowercaseFloorCurrencyMatchesTheSameOffersAsTheUppercaseCode()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedToolsArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var tools = MarketAggregateTools.CreateTools(new MarketAggregates(context));
        // Tool A's B2B PLN Hour 180-220 range is above the 150 floor; "pln" must match it exactly like "PLN".
        var lowercase = JsonDocument.Parse("""{"contractTypes":["B2B"],"salaryFloor":{"amount":150,"currency":"pln","period":"Hour"}}""").RootElement;
        var uppercase = JsonDocument.Parse("""{"contractTypes":["B2B"],"salaryFloor":{"amount":150,"currency":"PLN","period":"Hour"}}""").RootElement;

        var countTool = tools.Single(t => t.Name == "count_offers");
        var count = await InvokeAsync<OfferCountResult>(countTool, ToolArguments(countTool, lowercase));
        Assert.Equal((1, 1), (count.Count, count.SampleSize));
        Assert.Equivalent(await InvokeAsync<OfferCountResult>(countTool, ToolArguments(countTool, uppercase)), count);

        var percentilesTool = tools.Single(t => t.Name == "salary_percentiles");
        var percentiles = await InvokeAsync<SalaryPercentilesResult>(percentilesTool, ToolArguments(percentilesTool, lowercase));
        var group = Assert.Single(percentiles.Groups);
        Assert.Equal(("b2b", "PLN", SalaryPeriod.Hour, 200m, 200m, 200m, 1),
            (group.ContractType, group.Currency, group.Period, group.P25, group.P50, group.P75, group.SampleSize));
        Assert.Equivalent(await InvokeAsync<SalaryPercentilesResult>(percentilesTool, ToolArguments(percentilesTool, uppercase)), percentiles);

        var skillsTool = tools.Single(t => t.Name == "top_skills");
        var skills = await InvokeAsync<TopSkillsResult>(skillsTool, ToolArguments(skillsTool, lowercase));
        Assert.Equal(("Python", 1), (skills.Skills[0].Name, skills.Skills[0].Count));
        Assert.Equal(1, skills.SampleSize);
        Assert.Equivalent(await InvokeAsync<TopSkillsResult>(skillsTool, ToolArguments(skillsTool, uppercase)), skills);

        var trendTool = tools.Single(t => t.Name == "skill_trend");
        var trend = await InvokeAsync<SkillTrendResult>(trendTool, ToolArguments(trendTool, lowercase));
        var month = Assert.Single(trend.Months);
        Assert.Equal((new DateOnly(2026, 11, 1), 1, 1), (month.Month, month.Count, month.SampleSize));
        Assert.Equivalent(await InvokeAsync<SkillTrendResult>(trendTool, ToolArguments(trendTool, uppercase)), trend);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SqlTextInAFilterValueIsMatchedAsALiteralAndTheOffersTableStaysIntact()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedToolsArchiveAsync(db);
        await using var context = PostgresContainerFixture.NewContext(db);
        var tools = MarketAggregateTools.CreateTools(new MarketAggregates(context));
        var hostile = new OfferSearchFilters(seniorities: ["'; DROP TABLE offers; --"]);

        var countTool = tools.Single(t => t.Name == "count_offers");
        var count = await InvokeAsync<OfferCountResult>(countTool, Filters(countTool, hostile));
        Assert.Equal((0, 0), (count.Count, count.SampleSize));

        var percentilesTool = tools.Single(t => t.Name == "salary_percentiles");
        var percentiles = await InvokeAsync<SalaryPercentilesResult>(percentilesTool, Filters(percentilesTool, hostile));
        Assert.Empty(percentiles.Groups);
        Assert.Equal(0, percentiles.SampleSize);

        var skillsTool = tools.Single(t => t.Name == "top_skills");
        var skills = await InvokeAsync<TopSkillsResult>(skillsTool, Filters(skillsTool, hostile));
        Assert.Empty(skills.Skills);
        Assert.Equal(0, skills.SampleSize);

        var trendTool = tools.Single(t => t.Name == "skill_trend");
        var trend = await InvokeAsync<SkillTrendResult>(trendTool, new AIFunctionArguments
        {
            ["filters"] = JsonSerializer.SerializeToElement(hostile, trendTool.JsonSerializerOptions),
            ["skill"] = "Python",
        });
        Assert.Empty(trend.Months);
        Assert.Equal((0, 0), (trend.UndatedOffersExcluded, trend.SampleSize));

        await using var fresh = PostgresContainerFixture.NewContext(db);
        Assert.Equal(3, await fresh.Offers.CountAsync());
    }

    private static AIFunctionArguments Filters(AIFunction tool, OfferSearchFilters filters) => new()
    {
        ["filters"] = JsonSerializer.SerializeToElement(filters, tool.JsonSerializerOptions),
    };

    private static AIFunctionArguments ToolArguments(AIFunction tool, JsonElement filters)
    {
        var arguments = new AIFunctionArguments { ["filters"] = filters };
        if (tool.Name == "skill_trend")
        {
            arguments["skill"] = "Python";
        }

        return arguments;
    }

    private static async Task<T> InvokeAsync<T>(AIFunction tool, AIFunctionArguments arguments)
    {
        var element = Assert.IsType<JsonElement>(await tool.InvokeAsync(arguments));
        return element.Deserialize<T>(tool.JsonSerializerOptions)
            ?? throw new InvalidOperationException($"The tool {tool.Name} returned no result.");
    }

    /// <summary>
    /// Three offers: a senior B2B offer in Warsaw posted 2026-11-05 with Python and a B2B PLN Hour 180-220 range;
    /// a mid UoP offer posted 2026-11-20 with C# required, Python nice and a UoP PLN Month 20000-24000 range; and
    /// an undated offer with Python and no salary.
    /// </summary>
    private static async Task SeedToolsArchiveAsync(string db)
    {
        await SeedOfferAsync(db, "tool-a", raw => new Offer("Tool A", "https://example.test/tool-a", raw)
        {
            Seniority = "senior",
            ContractTypes = ["B2B"],
            Locations = ["Warszawa"],
            PostedDate = new DateOnly(2026, 11, 5),
            RequiredSkills = ["Python"],
            SalaryRanges = [new SalaryRange("B2B", 180m, 220m, "PLN", SalaryPeriod.Hour)],
        });
        await SeedOfferAsync(db, "tool-b", raw => new Offer("Tool B", "https://example.test/tool-b", raw)
        {
            Seniority = "mid",
            ContractTypes = ["UoP"],
            PostedDate = new DateOnly(2026, 11, 20),
            RequiredSkills = ["C#"],
            NiceToHaveSkills = ["Python"],
            SalaryRanges = [new SalaryRange("UoP", 20000m, 24000m, "PLN", SalaryPeriod.Month)],
        });
        await SeedOfferAsync(db, "tool-c", raw => new Offer("Tool C", "https://example.test/tool-c", raw)
        {
            RequiredSkills = ["Python"],
        });
    }

    private static async Task SeedOfferAsync(string db, string label, Func<long, Offer> build)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(label)));
        await using var context = PostgresContainerFixture.NewContext(db);
        var raw = new RawOffer("fixture", $"{label}-{Guid.NewGuid():N}", DateTimeOffset.UtcNow, "{}", hash);
        await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
        var offer = build(raw.Id);
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, hash, ExtractionStatus.Succeeded, 1, null, null, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }
}
