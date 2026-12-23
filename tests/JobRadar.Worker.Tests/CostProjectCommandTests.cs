using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cost;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests;

/// <summary>
/// The worker's <c>cost-project</c> command against a migrated Postgres database (M1-T11 AC7, AC9, AC11). One test
/// redirects the process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class CostProjectCommandTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string ExtractModel = "vendor-a/extract-1";
    private const string RankModel = "vendor-b/rank-2";
    private const string EmbedModel = "vendor-c/embed-3";
    private const string Environment = "staging";
    private static readonly DateTimeOffset T = new(2026, 12, 19, 9, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// Pinned slugs, Llm:BaseUrl blank, all six limits, complete prices (a positive RequestUsd on every model) and
    /// volumes. Worked out by hand: extraction 1240 requests of (10000 + 100) × 0.1/1e6 + 1000 × 0.4/1e6 + 0.0001
    /// = 0.00151 each, 1.8724; ranking 930 requests 20.739, rescoring 30 requests 0.669, embeddings 465 requests 0.63333;
    /// 23.91373 USD a month in all.
    /// </summary>
    private static Dictionary<string, string?> Approvable() => new()
    {
        ["Llm:BaseUrl"] = string.Empty,
        ["Llm:Steps:Extraction:Model"] = ExtractModel,
        ["Llm:Steps:Ranking:Model"] = RankModel,
        // The shipped appsettings.json pins a judge model; blank here means no criteria-judge step.
        ["Llm:Steps:CriteriaJudge:Model"] = string.Empty,
        ["Llm:Embeddings:Model"] = EmbedModel,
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
        // No board setups, so the hand-computed totals are the other steps' alone; the board-setup tests set it.
        ["CostProjection:Volumes:BoardSetupsPerMonth"] = "0",
        ["CostProjection:Prices:0:Model"] = ExtractModel,
        ["CostProjection:Prices:0:InputUsdPerMillionTokens"] = "0.1",
        ["CostProjection:Prices:0:OutputUsdPerMillionTokens"] = "0.4",
        ["CostProjection:Prices:0:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:0:RequestUsd"] = "0.0001",
        ["CostProjection:Prices:0:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:0:Coverage"] = "all-charges",
        ["CostProjection:Prices:1:Model"] = RankModel,
        ["CostProjection:Prices:1:InputUsdPerMillionTokens"] = "1",
        ["CostProjection:Prices:1:OutputUsdPerMillionTokens"] = "4",
        ["CostProjection:Prices:1:RequestOverheadTokens"] = "200",
        ["CostProjection:Prices:1:RequestUsd"] = "0.0001",
        ["CostProjection:Prices:1:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:1:Coverage"] = "all-charges",
        ["CostProjection:Prices:2:Model"] = EmbedModel,
        ["CostProjection:Prices:2:InputUsdPerMillionTokens"] = "0.02",
        ["CostProjection:Prices:2:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:2:RequestUsd"] = "0.001",
        ["CostProjection:Prices:2:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:2:Coverage"] = "all-charges",
    };

    private const string TailoringModelSetting = "Llm:Steps:Tailoring:Model";
    private const string TailoringInputSetting = "Llm:Limits:Tailoring:MaxInputTokens";
    private const string TailoringOutputSetting = "Llm:Limits:Tailoring:MaxOutputTokens";
    private const string TailoringVolumeSetting = "CostProjection:Volumes:TailoringAttemptsPerMonth";
    private const string TailoringModel = "vendor-e/tailor-1";

    private static Dictionary<string, string?> WithTailoring() => With(
        (TailoringModelSetting, TailoringModel),
        (TailoringInputSetting, "10000"),
        (TailoringOutputSetting, "500"),
        (TailoringVolumeSetting, "100"),
        ("CostProjection:Prices:3:Model", TailoringModel),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", "2"),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "3"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "100"),
        ("CostProjection:Prices:3:RequestUsd", "0.01"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TailoringIsPersistedAndLoggedInTheSameApprovalWithTheCombinedWarning()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, WithTailoring());

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(27.08373m, row.ProjectedMonthlyUsd);
        Assert.True(row.Warning);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        Assert.Equal(6, breakdown.RootElement.GetArrayLength());
        var tailoring = Assert.Single(breakdown.RootElement.EnumerateArray(), e => e.GetProperty("step").GetString() == "tailoring");
        Assert.Equal(100L, tailoring.GetProperty("requests").GetInt64());
        Assert.Equal(3.17m, tailoring.GetProperty("usd").GetDecimal());
        var stepLog = Assert.Single(run.Logs, e => e.State.Any(p => p.Key == "Step" && Equals(p.Value, "tailoring")));
        Assert.Contains(stepLog.State, p => p.Key == "Requests" && Equals(p.Value, 100L));
        Assert.Contains(stepLog.State, p => p.Key == "Usd" && Equals(p.Value, 3.17m));
        var warning = Assert.Single(run.Logs, e => e.Level == LogLevel.Warning);
        Assert.Contains("90.3", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExactlyThirtyDollarsRecordsAnApprovalButATinyExcessDoesNotWriteAnother()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = WithTailoring();
        settings[TailoringVolumeSetting] = "1";
        settings["CostProjection:Prices:3:RequestUsd"] = "6.06457";

        Assert.Equal(0, (await RunAsync(db, settings)).ExitCode);
        var approved = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(30m, approved.ProjectedMonthlyUsd);

        settings["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = "3.0000000000000000000000000001";
        var refused = await RunAsync(db, settings);

        Assert.Equal(2, refused.ExitCode);
        Assert.Equal(approved.Id, Assert.Single(await ApprovalsAsync(db)).Id);
        Assert.Contains(Assert.Single(refused.Logs, e => e.Level == LogLevel.Warning).State,
            p => p.Key == "Reason" && Equals(p.Value, "over_budget"));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(TailoringModelSetting, "vendor-e/not-priced", "missing_price")]
    [InlineData("CostProjection:Prices:3:OutputUsdPerMillionTokens", null, "invalid_price")]
    [InlineData(TailoringVolumeSetting, null, "invalid_volume")]
    [InlineData(TailoringVolumeSetting, "", "invalid_volume")]
    [InlineData(TailoringVolumeSetting, "0", "invalid_volume")]
    [InlineData(TailoringVolumeSetting, "10000001", "invalid_volume")]
    public async Task IncompleteTailoringConfigurationDoesNotApproveOrLogItsValue(string key, string? value, string reason)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = WithTailoring();
        settings[key] = value;

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Equal(["Reason", "Setting", "{OriginalFormat}"], entry.State.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, reason));
        if (!string.IsNullOrEmpty(value))
        {
            Assert.All(entry.AllText(), text => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(TailoringModelSetting, ExtractModel)]
    [InlineData(TailoringInputSetting, "9999")]
    [InlineData(TailoringOutputSetting, "499")]
    [InlineData(TailoringVolumeSetting, "101")]
    [InlineData("CostProjection:Prices:4:InputUsdPerMillionTokens", "1.5")]
    public async Task AChangedTailoringAssumptionRequiresANewApprovalEvenWhenStillWithinBudget(string key, string value)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = WithTailoring();
        settings["CostProjection:Prices:4:Model"] = TailoringModel;
        settings["CostProjection:Prices:4:InputUsdPerMillionTokens"] = "1";
        settings["CostProjection:Prices:4:OutputUsdPerMillionTokens"] = "2";
        settings["CostProjection:Prices:4:RequestOverheadTokens"] = "50";
        settings["CostProjection:Prices:4:RequestUsd"] = "0";
        settings["CostProjection:Prices:4:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:4:Coverage"] = "all-charges";
        Assert.Equal(0, (await RunAsync(db, settings)).ExitCode);
        var original = Assert.Single(await ApprovalsAsync(db));
        var expiry = original.ExpiresAt;
        var allowance = Assert.IsType<ApprovedTailoringAllowance>(await FindTailoringAsync(db, settings, Environment, expiry.AddTicks(-1)));
        Assert.Equal(100L, allowance.MonthlyAttempts);
        Assert.Equal(original.Id, allowance.Approval.Id);
        Assert.Null(await FindTailoringAsync(db, settings, Environment, expiry));
        Assert.Null(await FindTailoringAsync(db, settings, "production", T));

        settings[key] = value;
        var changed = CostProjection.Evaluate(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        Assert.True(changed.Approved, changed.Reason);
        if (key == "CostProjection:Prices:4:InputUsdPerMillionTokens")
        {
            Assert.Equal(original.ProjectedMonthlyUsd, changed.MonthlyUsd);
        }

        Assert.Null(await FindTailoringAsync(db, settings, Environment, T));
        Assert.Equal(0, (await RunAsync(db, settings)).ExitCode);
        var renewed = Assert.IsType<ApprovedTailoringAllowance>(await FindTailoringAsync(db, settings, Environment, T));
        Assert.NotEqual(original.Id, renewed.Approval.Id);
        Assert.Equal(key == TailoringVolumeSetting ? 101L : 100L, renewed.MonthlyAttempts);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutTailoringALegacyApprovalStillMatchesButGrantsNoTailoringAllowance()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, (await RunAsync(db, Approvable())).ExitCode);
        var legacy = Assert.Single(await ApprovalsAsync(db));
        var disabled = With((TailoringModelSetting, " "), (TailoringOutputSetting, "not-needed"));

        Assert.Equal(legacy.Id, (await FindValidAsync(db, disabled, Environment, T))?.Id);
        Assert.Null(await FindTailoringAsync(db, disabled, Environment, T));
        Assert.Null(await FindTailoringAsync(db, WithTailoring(), Environment, T));
    }

    private static async Task<ApprovedTailoringAllowance?> FindTailoringAsync(
        string db, Dictionary<string, string?> settings, string environment, DateTimeOffset now)
    {
        var builder = WorkerHost.CreateBuilder([]);
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        using var host = builder.Build();
        var effective = host.Services.GetRequiredService<EffectiveLlmSettings>();
        await using var context = PostgresContainerFixture.NewContext(db);
        return await CostApprovals.FindTailoringAllowanceAsync(context, builder.Configuration, effective, environment, now, CancellationToken.None);
    }

    // ---- AC7: an approval with its breakdown -------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PinnedPricedSettingsExitZeroAndRecordOneApprovalWithTheHandComputedBreakdown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, Approvable());

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(Environment, row.Environment);
        Assert.Matches("^[0-9a-f]{64}$", row.AssumptionsHash);
        Assert.Equal(23.91373m, row.ProjectedMonthlyUsd);
        Assert.False(row.Warning);
        Assert.Equal(T, row.CreatedAt);
        Assert.Equal(T.AddDays(30), row.ExpiresAt);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        Assert.Equal(
            [("extraction", 1240L, 1.8724m), ("ranking", 930L, 20.739m), ("rescoring", 30L, 0.669m), ("embeddings", 465L, 0.63333m), ("board-setup", 0L, 0m)],
            breakdown.RootElement.EnumerateArray().Select(e =>
                (e.GetProperty("step").GetString(), e.GetProperty("requests").GetInt64(), e.GetProperty("usd").GetDecimal())));
        Assert.Equal(row.Id, (await FindValidAsync(db, Approvable(), Environment, T))?.Id);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AProjectionAboveEightyPercentIsRecordedWithAWarningNamingTheShareOfTheBudget()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = Approvable();
        settings["CostProjection:Volumes:RankedOffersPerDay"] = "11";

        var run = await RunAsync(db, settings);

        // Ranking 11 × 31 × 3 = 1023 requests at 0.0223 = 22.8129; total 25.98763 (86.6% of 30).
        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(25.98763m, row.ProjectedMonthlyUsd);
        Assert.True(row.Warning);
        var warning = Assert.Single(run.Logs, e => e.Level == LogLevel.Warning);
        Assert.Contains("86.6", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnExplicitZeroRequestUsdIsAcceptedAndPricedAsZero()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, With(("CostProjection:Prices:0:RequestUsd", "0")));

        // Extraction without its 0.0001 flat fee: 1240 × 0.00141 = 1.7484; total 23.78973.
        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(23.78973m, row.ProjectedMonthlyUsd);
    }

    // ---- AC9: no approval -------------------------------------------------------------------------------------

    public static TheoryData<string, string, string> Refusals() => new()
    {
        { "Llm:Steps:Ranking:Model", "@preset/ranking", "unpinned_model" },
        { "Llm:Steps:Ranking:Model", "vendor-b/rank-2:online", "unsupported_route" },
        { "CostProjection:Prices:2:Coverage", string.Empty, "uncovered_charge" },
        { "Llm:Limits:Ranking:MaxInputTokens", string.Empty, "invalid_limit" },
        { "Llm:Limits:Embeddings:MaxBatchSize", "ten", "invalid_limit" },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", string.Empty, "invalid_price" },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "1,5", "invalid_price" },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-1", "invalid_price" },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "-1e-29", "invalid_price" },
        { "CostProjection:Prices:2:RequestUsd", "-0.0000000000000000000000000000001", "invalid_price" },
        { "CostProjection:Prices:1:OutputUsdPerMillionTokens", "Infinity", "invalid_price" },
        { "CostProjection:Prices:1:OutputUsdPerMillionTokens", "NaN", "invalid_price" },
        { "CostProjection:Prices:1:InputUsdPerMillionTokens", "0", "invalid_price" },
        { "CostProjection:Prices:0:OutputUsdPerMillionTokens", "0.0", "invalid_price" },
        { "CostProjection:Prices:2:InputUsdPerMillionTokens", "0e0", "invalid_price" },
        { "CostProjection:Volumes:EmbeddedInputsPerDay", "lots", "invalid_volume" },
        { "Ranking:MaxAttempts", "6", "invalid_retries" },
        { "Extraction:MaxAttempts", "two", "invalid_retries" },
        { "Ranking:MaxAttempts", string.Empty, "invalid_retries" },
        { "Extraction:MaxAttempts", " ", "invalid_retries" },
        { "CostProjection:Prices:2:OutputUsdPerMillionTokens", string.Empty, "invalid_price" },
        { "CostProjection:Prices:2:OutputUsdPerMillionTokens", "  ", "invalid_price" },
        { "Llm:BaseUrl", "https://llm.example.test/v1", "unsupported_endpoint" },
        { "CostProjection:Volumes:RankedOffersPerDay", "20", "over_budget" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Refusals))]
    public async Task AnUnapprovableSettingExitsTwoWritesNoRowAndLogsOneReasonCode(string key, string value, string reason)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = Approvable();
        settings[key] = value;

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Equal("JobRadar.Worker.CostProjectCommand", entry.Category);
        Assert.Equal(["Reason", "Setting", "{OriginalFormat}"], entry.State.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, reason));
        Assert.DoesNotContain("USD", entry.Message, StringComparison.Ordinal);
        if (value.Trim().Length > 0 && reason != "over_budget")
        {
            Assert.All(run.Logs, e => Assert.All(e.AllText(), text => Assert.DoesNotContain(value, text, StringComparison.Ordinal)));
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AHigherPricedEntryWithoutItsModelNextToValidPricesExitsTwoAsInvalidPriceWithNoRow(string? model)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = Approvable();
        if (model is not null)
        {
            settings["CostProjection:Prices:3:Model"] = model;
        }

        settings["CostProjection:Prices:3:InputUsdPerMillionTokens"] = "900";
        settings["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = "900";
        settings["CostProjection:Prices:3:RequestOverheadTokens"] = "200";
        settings["CostProjection:Prices:3:RequestUsd"] = "0.5";
        settings["CostProjection:Prices:3:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:3:Coverage"] = "all-charges";

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Equal(["Reason", "Setting", "{OriginalFormat}"], entry.State.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, "invalid_price"));
        Assert.Contains(entry.State, p => p.Key == "Setting" && Equals(p.Value, "CostProjection:Prices:3:Model"));
        Assert.All(run.Logs, e => Assert.All(e.AllText(), text => Assert.DoesNotContain("900", text, StringComparison.Ordinal)));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("Vendor-B/Rank-2")]
    [InlineData("vendor-b/rank-2:online")]
    [InlineData("@preset/ranking")]
    [InlineData("openrouter/auto")]
    [InlineData("vendor-b")]
    public async Task AHigherPricedEntryWithAMalformedModelNextToValidPricesExitsTwoAsInvalidPriceWithNoRow(string model)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = Approvable();
        settings["CostProjection:Prices:3:Model"] = model;
        settings["CostProjection:Prices:3:InputUsdPerMillionTokens"] = "900";
        settings["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = "900";
        settings["CostProjection:Prices:3:RequestOverheadTokens"] = "200";
        settings["CostProjection:Prices:3:RequestUsd"] = "0.5";
        settings["CostProjection:Prices:3:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:3:Coverage"] = "all-charges";

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Equal("JobRadar.Worker.CostProjectCommand", entry.Category);
        Assert.Equal(["Reason", "Setting", "{OriginalFormat}"], entry.State.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, "invalid_price"));
        Assert.Contains(entry.State, p => p.Key == "Setting" && Equals(p.Value, "CostProjection:Prices:3:Model"));
        Assert.All(run.Logs, e => Assert.All(e.AllText(), text =>
        {
            Assert.DoesNotContain(model, text, StringComparison.Ordinal);
            Assert.DoesNotContain("900", text, StringComparison.Ordinal);
        }));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("InputUsdPerMillionTokens", "-1", "invalid_price")]
    [InlineData("OutputUsdPerMillionTokens", "0", "invalid_price")]
    [InlineData("Coverage", "tokens-only", "uncovered_charge")]
    public async Task AnInvalidPriceEntryForAModelNoStepUsesExitsTwoWithNoRow(string field, string value, string reason)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = Approvable();
        settings["CostProjection:Prices:3:Model"] = "vendor-z/unused-9";
        settings["CostProjection:Prices:3:InputUsdPerMillionTokens"] = "0.3";
        settings["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = "0.6";
        settings["CostProjection:Prices:3:RequestOverheadTokens"] = "10";
        settings["CostProjection:Prices:3:RequestUsd"] = "0";
        settings["CostProjection:Prices:3:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:3:Coverage"] = "all-charges";
        settings[$"CostProjection:Prices:3:{field}"] = value;

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, reason));
        Assert.Contains(entry.State, p => p.Key == "Setting" && Equals(p.Value, $"CostProjection:Prices:3:{field}"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StepTotalsThatFitButWhoseSumOverflowsExitTwoAsOverBudgetWithNoRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = Approvable();
        settings["CostProjection:Prices:0:RequestUsd"] = "5e25";
        settings["CostProjection:Prices:1:RequestUsd"] = "5e25";
        settings["CostProjection:Volumes:CvReplacementsPerMonth"] = "0";

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, "over_budget"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnmigratedDatabaseIsAnOperationalFailureLoggedWithTheExceptionTypeOnly()
    {
        var db = await postgres.CreateEmptyDatabaseAsync();

        var run = await RunAsync(db, Approvable());

        Assert.Equal(1, run.ExitCode);
        var error = Assert.Single(run.Logs, e => e.Level == LogLevel.Error && e.Category == "JobRadar.Worker.CostProjectCommand");
        Assert.Contains(error.State, p => p.Key == "ExceptionType" && Equals(p.Value, "DbUpdateException"));
        Assert.Null(error.Exception);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADatabaseFailureWritesOnlyContentFreeLinesToTheRealConsole()
    {
        var db = await postgres.CreateEmptyDatabaseAsync();
        int exitCode;
        string stdout;
        string stderr;
        using (var output = new CapturedConsole())
        {
            exitCode = await WorkerHost.RunAsync(["cost-project"], builder =>
            {
                builder.Configuration.AddInMemoryCollection(Approvable());
                builder.Configuration["ConnectionStrings:JobRadar"] = db;
                builder.Configuration["RAILWAY_ENVIRONMENT_NAME"] = Environment;
                builder.Configuration["Logging:LogLevel:Default"] = "Trace";
                builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(T));
            });
            stdout = output.StandardOutput;
            stderr = output.StandardError;
        }

        Assert.Equal(1, exitCode);
        var console = stdout + stderr;

        // The command's own line, with the exception type only.
        Assert.Contains("Cost projection failed (DbUpdateException)", console, StringComparison.Ordinal);

        // EF Core logged the failed command (a framework category): its SQL, the server's message and any stack never
        // reach the console, only placeholders and exception type names.
        Assert.Contains("Microsoft.EntityFrameworkCore", console, StringComparison.Ordinal);
        Assert.DoesNotContain("cost_approvals", console, StringComparison.Ordinal);
        Assert.DoesNotContain("INSERT INTO", console, StringComparison.Ordinal);
        Assert.DoesNotContain("does not exist", console, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", console, StringComparison.Ordinal);
        var databaseName = Assert.IsType<string>(new Npgsql.NpgsqlConnectionStringBuilder(db).Database);
        Assert.DoesNotContain(databaseName, console, StringComparison.Ordinal);
    }

    // ---- AC11: validity --------------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheApprovalHoldsUntilOneTickBeforeThirtyDaysForTheSameSettingsAndEnvironmentOnly()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, (await RunAsync(db, Approvable())).ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        var expiry = T.AddDays(30);

        Assert.Equal(row.Id, (await FindValidAsync(db, Approvable(), Environment, expiry.AddTicks(-1)))?.Id);
        Assert.Null(await FindValidAsync(db, Approvable(), Environment, expiry));
        Assert.Null(await FindValidAsync(db, Approvable(), "production", T));
        Assert.Null(await FindValidAsync(db, With(("Ranking:MaxAttempts", "2")), Environment, T));
        Assert.Null(await FindValidAsync(db, With(("Llm:Steps:Ranking:Model", ExtractModel)), Environment, T));
        Assert.Null(await FindValidAsync(db, With(("Llm:Limits:Embeddings:MaxBatchSize", "9")), Environment, T));
        Assert.Null(await FindValidAsync(db, With(("CostProjection:Prices:2:RequestUsd", "0.002")), Environment, T));
        Assert.Null(await FindValidAsync(db, With(("Llm:BaseUrl", "https://llm.example.test/v1")), Environment, T));
        Assert.Null(await FindValidAsync(db, With(LowerRankingDuplicate("0.5")), Environment, T));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACreationClockWithSubMicrosecondTicksIsRecordedAtDatabasePrecisionAndHoldsUntilOneTickBeforeItsExpiry()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var clock = T.AddTicks(17);
        var recorded = T.AddTicks(10);

        Assert.Equal(0, (await RunAsync(db, Approvable(), clock)).ExitCode);

        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(recorded, row.CreatedAt);
        Assert.Equal(recorded.AddDays(30), row.ExpiresAt);
        Assert.Equal(row.Id, (await FindValidAsync(db, Approvable(), Environment, row.ExpiresAt.AddTicks(-1)))?.Id);
        Assert.Null(await FindValidAsync(db, Approvable(), Environment, row.ExpiresAt));
    }

    [Fact]
    public void AnApprovalBuiltAtASubMicrosecondInstantKeepsTheSameCreationAndExpiryTheDatabaseStores()
    {
        var approval = new CostApproval(Environment, new string('a', 64), 1m, false, "[]", T.AddTicks(9));

        Assert.Equal(T, approval.CreatedAt);
        Assert.Equal(T.AddDays(30), approval.ExpiresAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingALowerDuplicatePriceDeclarationInvalidatesTheApprovalThoughTheProjectionIsUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, (await RunAsync(db, With(LowerRankingDuplicate("0.5")))).ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));

        Assert.Equal(23.91373m, row.ProjectedMonthlyUsd);
        Assert.Equal(row.Id, (await FindValidAsync(db, With(LowerRankingDuplicate("0.5")), Environment, T))?.Id);
        Assert.Null(await FindValidAsync(db, With(LowerRankingDuplicate("0.6")), Environment, T));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingAValidPriceOfAModelNoStepUsesInvalidatesTheApprovalThoughTheProjectionIsUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, (await RunAsync(db, With(UnusedModelEntry("0.3")))).ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));

        Assert.Equal(23.91373m, row.ProjectedMonthlyUsd);
        Assert.Equal(row.Id, (await FindValidAsync(db, With(UnusedModelEntry("0.3")), Environment, T))?.Id);
        Assert.Null(await FindValidAsync(db, With(UnusedModelEntry("0.4")), Environment, T));
    }

    /// <summary>A valid price entry for a model no step uses, with the given input rate.</summary>
    private static (string Key, string Value)[] UnusedModelEntry(string input) =>
    [
        ("CostProjection:Prices:3:Model", "vendor-z/unused-9"),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", input),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "0.6"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "10"),
        ("CostProjection:Prices:3:RequestUsd", "0"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"),
    ];

    /// <summary>A second price entry for the ranking model, lower than entry 1 in every field, with the given input rate.</summary>
    private static (string Key, string Value)[] LowerRankingDuplicate(string input) =>
    [
        ("CostProjection:Prices:3:Model", RankModel),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", input),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "2"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "50"),
        ("CostProjection:Prices:3:RequestUsd", "0"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"),
    ];

    // ---- M1-T4 AC16: turning the cascade on voids an approval recorded with it off ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalRecordedWithTheCascadeOffHoldsUntilOnlyTheCascadeIsTurnedOn()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = WithScreeningSettings("false");

        var run = await RunAsync(db, settings);

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(row.Id, (await FindValidAsync(db, settings, Environment, T))?.Id);

        var on = new Dictionary<string, string?>(settings) { ["Ranking:Cascade:Enabled"] = "true" };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(on).Build();
        var projected = JobRadar.Core.Cost.CostProjection.Evaluate(configuration);
        Assert.True(projected.Approved, projected.Reason);
        Assert.NotEqual(row.AssumptionsHash, projected.AssumptionsHash);
        Assert.Null(await FindValidAsync(db, on, Environment, T));
    }

    // ---- #268: the board-setup step ----------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheBoardSetupStepIsLoggedAndStoredInTheApprovalBreakdown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = With(
            ("CostProjection:Volumes:BoardSetupsPerMonth", "4"), ("Llm:Limits:BoardSetup:MaxCalls", "30"), ("Llm:Limits:BoardSetup:MaxUsd", "0.25"));

        var run = await RunAsync(db, settings);

        // 4 × 30 = 120 requests, 4 × 0.25 = 1.00 USD; 23.91373 + 1.00 = 24.91373.
        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(24.91373m, row.ProjectedMonthlyUsd);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        var setup = Assert.Single(breakdown.RootElement.EnumerateArray(), e => e.GetProperty("step").GetString() == "board-setup");
        Assert.Equal(120L, setup.GetProperty("requests").GetInt64());
        Assert.Equal(1.00m, setup.GetProperty("usd").GetDecimal());
        var stepLog = Assert.Single(run.Logs, e => e.State.Any(p => p.Key == "Step" && Equals(p.Value, "board-setup")));
        Assert.StartsWith("Cost projection step board-setup", stepLog.Message, StringComparison.Ordinal);
        Assert.Contains(stepLog.State, p => p.Key == "Requests" && Equals(p.Value, 120L));
        Assert.Contains(stepLog.State, p => p.Key == "Usd" && Equals(p.Value, 1.00m));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABoardSetupStepThatTakesTheTotalOverTheBudgetExitsTwoAndRecordsNoApproval()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // 23.91373 + 7 × 1.00 = 30.91373, above 30.
        var settings = With(("CostProjection:Volumes:BoardSetupsPerMonth", "7"), ("Llm:Limits:BoardSetup:MaxUsd", "1"));

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        Assert.Contains(Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning).State,
            p => p.Key == "Reason" && Equals(p.Value, "over_budget"));
    }

    // ---- M1-T7: the criteria-judge step -------------------------------------------------------------------------

    private const string JudgeModelSetting = "Llm:Steps:CriteriaJudge:Model";
    private const string JudgeVolumeSetting = "CostProjection:Volumes:JudgedOffersPerDay";

    /// <summary>
    /// Approvable plus a pinned judge model, both judge limits, 300 judged offers a day and its price entry (Prices:3).
    /// The step: 9300 requests of (16000 + 100) × 0.02/1e6 + 200 × 0.1/1e6 + 0.00001 = 0.000352 each, 3.2736;
    /// 27.18733 USD a month in all.
    /// </summary>
    private static Dictionary<string, string?> WithCriteriaJudge() => With(
        (JudgeModelSetting, "vendor-f/judge-1"),
        ("Llm:Limits:CriteriaJudge:MaxInputTokens", "16000"),
        ("Llm:Limits:CriteriaJudge:MaxOutputTokens", "200"),
        (JudgeVolumeSetting, "300"),
        ("CostProjection:Prices:3:Model", "vendor-f/judge-1"),
        ("CostProjection:Prices:3:InputUsdPerMillionTokens", "0.02"),
        ("CostProjection:Prices:3:OutputUsdPerMillionTokens", "0.1"),
        ("CostProjection:Prices:3:RequestOverheadTokens", "100"),
        ("CostProjection:Prices:3:RequestUsd", "0.00001"),
        ("CostProjection:Prices:3:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:3:Coverage", "all-charges"));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AConfiguredCriteriaJudgeIsPersistedInTheBreakdownAndLoggedAsItsOwnStep()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, WithCriteriaJudge());

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(27.18733m, row.ProjectedMonthlyUsd);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        var judge = Assert.Single(breakdown.RootElement.EnumerateArray(), e => e.GetProperty("step").GetString() == "criteria-judge");
        Assert.Equal(9300L, judge.GetProperty("requests").GetInt64());
        Assert.Equal(3.2736m, judge.GetProperty("usd").GetDecimal());
        var stepLog = Assert.Single(run.Logs, e => e.State.Any(p => p.Key == "Step" && Equals(p.Value, "criteria-judge")));
        Assert.Contains(stepLog.State, p => p.Key == "Requests" && Equals(p.Value, 9300L));
        Assert.Contains(stepLog.State, p => p.Key == "Usd" && Equals(p.Value, 3.2736m));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(JudgeModelSetting, "vendor-f/not-priced", "missing_price")]
    [InlineData(JudgeVolumeSetting, "0", "invalid_volume")]
    [InlineData(JudgeVolumeSetting, "many", "invalid_volume")]
    public async Task AnIncompleteCriteriaJudgeConfigurationDoesNotApproveOrLogItsValue(string key, string value, string reason)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = WithCriteriaJudge();
        settings[key] = value;

        var run = await RunAsync(db, settings);

        Assert.Equal(2, run.ExitCode);
        Assert.Empty(await ApprovalsAsync(db));
        var entry = Assert.Single(run.Logs, e => e.Level >= LogLevel.Warning);
        Assert.Equal(["Reason", "Setting", "{OriginalFormat}"], entry.State.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(entry.State, p => p.Key == "Reason" && Equals(p.Value, reason));
        Assert.All(entry.AllText(), text => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnApprovalRecordedWithoutTheCriteriaJudgeHoldsUntilOnlyTheJudgeIsConfigured()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, (await RunAsync(db, Approvable())).ExitCode);
        var withoutJudge = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(withoutJudge.Id, (await FindValidAsync(db, Approvable(), Environment, T))?.Id);

        var withJudge = WithCriteriaJudge();

        Assert.Null(await FindValidAsync(db, withJudge, Environment, T));
        Assert.Equal(0, (await RunAsync(db, withJudge)).ExitCode);
        var renewed = await FindValidAsync(db, withJudge, Environment, T);
        Assert.NotNull(renewed);
        Assert.NotEqual(withoutJudge.Id, renewed.Id);
    }

    /// <summary>Approvable plus the screening model, both screening limits and the screening price entry (Prices:3).</summary>
    private static Dictionary<string, string?> WithScreeningSettings(string cascadeEnabled)
    {
        var settings = Approvable();
        settings["Ranking:Cascade:Enabled"] = cascadeEnabled;
        settings["Llm:Steps:Screening:Model"] = "vendor-d/screen-1";
        settings["Llm:Limits:Screening:MaxInputTokens"] = "20000";
        settings["Llm:Limits:Screening:MaxOutputTokens"] = "50";
        settings["CostProjection:Prices:3:Model"] = "vendor-d/screen-1";
        settings["CostProjection:Prices:3:InputUsdPerMillionTokens"] = "0.1";
        settings["CostProjection:Prices:3:OutputUsdPerMillionTokens"] = "0.4";
        settings["CostProjection:Prices:3:RequestOverheadTokens"] = "100";
        settings["CostProjection:Prices:3:RequestUsd"] = "0";
        settings["CostProjection:Prices:3:TokenBound"] = "utf8-bytes";
        settings["CostProjection:Prices:3:Coverage"] = "all-charges";
        return settings;
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static Dictionary<string, string?> With(params (string Key, string Value)[] changes)
    {
        var settings = Approvable();
        foreach (var (key, value) in changes)
        {
            settings[key] = value;
        }

        return settings;
    }

    private sealed record CommandRun(int ExitCode, IReadOnlyCollection<CapturedLogEntry> Logs);

    private static async Task<CommandRun> RunAsync(string connectionString, Dictionary<string, string?> settings, DateTimeOffset? clock = null)
    {
        var logs = new CollectingLoggerProvider();
        var exitCode = await WorkerHost.RunAsync(["cost-project"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Configuration["ConnectionStrings:JobRadar"] = connectionString;
            builder.Configuration["RAILWAY_ENVIRONMENT_NAME"] = Environment;
            builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(clock ?? T));
            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        });
        return new CommandRun(exitCode, logs.Entries);
    }

    private static async Task<List<CostApproval>> ApprovalsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.CostApprovals.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    private static async Task<CostApproval?> FindValidAsync(string connectionString, Dictionary<string, string?> settings, string environment, DateTimeOffset now)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var clock = new FakeTimeProvider(now);
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await CostApprovals.FindValidAsync(context, configuration, environment, clock.GetUtcNow(), CancellationToken.None);
    }

    // ---- M1-T1 (#297): the application helper allowance ----------------------------------------------------------

    private const string HelperModel = "vendor-g/helper-1";

    /// <summary>Approvable plus a priced helper: 40 submits of (8000 + 200) × 1/1e6 + 1000 × 2/1e6 + 0.001 = 0.0112, 0.448.</summary>
    private static Dictionary<string, string?> WithApplicationHelper() => With(
        ("Llm:Steps:ApplicationHelper:Model", HelperModel),
        ("Llm:Limits:ApplicationHelper:MaxInputTokens", "8000"),
        ("Llm:Limits:ApplicationHelper:MaxOutputTokens", "1000"),
        ("CostProjection:Volumes:ApplicationHelperSubmitsPerMonth", "40"),
        ("CostProjection:Prices:5:Model", HelperModel),
        ("CostProjection:Prices:5:InputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:5:OutputUsdPerMillionTokens", "2"),
        ("CostProjection:Prices:5:RequestOverheadTokens", "200"),
        ("CostProjection:Prices:5:RequestUsd", "0.001"),
        ("CostProjection:Prices:5:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:5:Coverage", "all-charges"));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheApplicationHelperAllowanceIsStoredOnTheApprovalWithItsBreakdownStep()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, WithApplicationHelper());

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(40L, row.ApplicationHelperSubmitsPerMonth);
        Assert.Equal(23.91373m + 0.448m, row.ProjectedMonthlyUsd);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        var helper = Assert.Single(breakdown.RootElement.EnumerateArray(), e => e.GetProperty("step").GetString() == "application-helper");
        Assert.Equal(40L, helper.GetProperty("requests").GetInt64());
        Assert.Equal(0.448m, helper.GetProperty("usd").GetDecimal());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheApplicationHelperOffTheApprovalHasNoAllowanceAndTodaysBreakdown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, Approvable());

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Null(row.ApplicationHelperSubmitsPerMonth);
        Assert.Equal(23.91373m, row.ProjectedMonthlyUsd);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        Assert.Equal(
            new List<string?> { "extraction", "ranking", "rescoring", "embeddings", "board-setup" },
            breakdown.RootElement.EnumerateArray().Select(e => e.GetProperty("step").GetString()).ToList());
    }

    // ---- M1-T1 (#299): the /ask market question and source-filter allowances -------------------------------------

    private const string MarketModel = "vendor-h/market-1";

    /// <summary>
    /// Approvable plus both blocks on one priced model (1 $/M in, 2 $/M out, 100 overhead, no request fee) at 1000 input
    /// and 100 output tokens a call, 0.0013 each: 10 questions give 0.013 per market step and 10 query embeddings of
    /// (2000 + 100) × 0.02/1e6 + 0.001 = 0.01042; 5 source-filter calls give 0.0065.
    /// </summary>
    private static Dictionary<string, string?> WithMarketAndSourceFilter() => With(
        ("Llm:Steps:MarketClassify:Model", MarketModel),
        ("Llm:Steps:MarketFilters:Model", MarketModel),
        ("Llm:Steps:MarketRerank:Model", MarketModel),
        ("Llm:Steps:MarketAnswer:Model", MarketModel),
        ("Llm:Steps:SourceFilter:Model", MarketModel),
        ("Llm:Limits:MarketClassify:MaxInputTokens", "1000"),
        ("Llm:Limits:MarketClassify:MaxOutputTokens", "100"),
        ("Llm:Limits:MarketFilters:MaxInputTokens", "1000"),
        ("Llm:Limits:MarketFilters:MaxOutputTokens", "100"),
        ("Llm:Limits:MarketRerank:MaxInputTokens", "1000"),
        ("Llm:Limits:MarketRerank:MaxOutputTokens", "100"),
        ("Llm:Limits:MarketAnswer:MaxInputTokens", "1000"),
        ("Llm:Limits:MarketAnswer:MaxOutputTokens", "100"),
        ("Llm:Limits:SourceFilter:MaxInputTokens", "1000"),
        ("Llm:Limits:SourceFilter:MaxOutputTokens", "100"),
        ("CostProjection:Volumes:MarketQuestionsPerMonth", "10"),
        ("CostProjection:Volumes:SourceFilterCallsPerMonth", "5"),
        ("CostProjection:Prices:7:Model", MarketModel),
        ("CostProjection:Prices:7:InputUsdPerMillionTokens", "1"),
        ("CostProjection:Prices:7:OutputUsdPerMillionTokens", "2"),
        ("CostProjection:Prices:7:RequestOverheadTokens", "100"),
        ("CostProjection:Prices:7:RequestUsd", "0"),
        ("CostProjection:Prices:7:TokenBound", "utf8-bytes"),
        ("CostProjection:Prices:7:Coverage", "all-charges"));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheMarketAndSourceFilterAllowancesAreStoredOnTheApprovalWithTheirBreakdownSteps()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();

        var run = await RunAsync(db, WithMarketAndSourceFilter());

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Equal(10L, row.MarketQuestionsPerMonth);
        Assert.Equal(5L, row.SourceFilterCallsPerMonth);
        Assert.Null(row.ApplicationHelperSubmitsPerMonth);
        Assert.Equal(23.91373m + (4 * 0.013m) + 0.01042m + 0.0065m, row.ProjectedMonthlyUsd);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        var steps = breakdown.RootElement.EnumerateArray()
            .ToDictionary(e => e.GetProperty("step").GetString()!, e => (e.GetProperty("requests").GetInt64(), e.GetProperty("usd").GetDecimal()));
        Assert.Equal((10L, 0.013m), steps["market-classify"]);
        Assert.Equal((10L, 0.013m), steps["market-filters"]);
        Assert.Equal((10L, 0.013m), steps["market-rerank"]);
        Assert.Equal((10L, 0.013m), steps["market-answer"]);
        Assert.Equal((10L, 0.01042m), steps["market-embedding"]);
        Assert.Equal((5L, 0.0065m), steps["source-filter"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutTheMarketAndSourceFilterVolumesTheApprovalHasNoAllowancesAndTodaysBreakdown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var settings = WithMarketAndSourceFilter();
        settings.Remove("CostProjection:Volumes:MarketQuestionsPerMonth");
        settings.Remove("CostProjection:Volumes:SourceFilterCallsPerMonth");

        var run = await RunAsync(db, settings);

        Assert.Equal(0, run.ExitCode);
        var row = Assert.Single(await ApprovalsAsync(db));
        Assert.Null(row.MarketQuestionsPerMonth);
        Assert.Null(row.SourceFilterCallsPerMonth);
        Assert.Equal(23.91373m, row.ProjectedMonthlyUsd);
        using var breakdown = JsonDocument.Parse(row.Breakdown);
        Assert.Equal(
            new List<string?> { "extraction", "ranking", "rescoring", "embeddings", "board-setup" },
            breakdown.RootElement.EnumerateArray().Select(e => e.GetProperty("step").GetString()).ToList());
    }

    private static CostApproval SeededApproval(string environment, DateTimeOffset createdAt, long? questions, long? calls) =>
        new(environment, new string('a', 64), 1m, false, "[]", createdAt)
        {
            MarketQuestionsPerMonth = questions,
            SourceFilterCallsPerMonth = calls,
        };

    private static async Task SeedAsync(string connectionString, params CostApproval[] approvals)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.CostApprovals.AddRange(approvals);
        await context.SaveChangesAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheAllowanceLookupsReturnTheNewestValidApprovalInTheEnvironmentThatHasEachAllowance()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var now = T + TimeSpan.FromDays(40);
        await SeedAsync(
            db,
            // Expired at now, though the newest with each allowance before the others were created.
            SeededApproval(Environment, now - TimeSpan.FromDays(31), questions: 999, calls: 999),
            SeededApproval(Environment, now - TimeSpan.FromDays(5), questions: 30, calls: null),
            SeededApproval(Environment, now - TimeSpan.FromDays(4), questions: null, calls: 70),
            // The newest valid one has neither allowance.
            SeededApproval(Environment, now - TimeSpan.FromDays(1), questions: null, calls: null),
            // Newer, but another environment.
            SeededApproval("production", now - TimeSpan.FromHours(1), questions: 500, calls: 500));

        await using var context = PostgresContainerFixture.NewContext(db);
        var questions = await CostApprovals.FindMarketQuestionAllowanceAsync(context, Environment, now, CancellationToken.None);
        var calls = await CostApprovals.FindSourceFilterAllowanceAsync(context, Environment, now, CancellationToken.None);

        Assert.Equal(30L, questions);
        Assert.Equal(70L, calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheAllowanceLookupsPreferTheHigherIdWhenTwoApprovalsShareTheirCreationTime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedAsync(db, SeededApproval(Environment, T, questions: 10, calls: 20));
        await SeedAsync(db, SeededApproval(Environment, T, questions: 11, calls: 21));

        await using var context = PostgresContainerFixture.NewContext(db);

        Assert.Equal(11L, await CostApprovals.FindMarketQuestionAllowanceAsync(context, Environment, T, CancellationToken.None));
        Assert.Equal(21L, await CostApprovals.FindSourceFilterAllowanceAsync(context, Environment, T, CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheAllowanceLookupsAreNullWhenNoValidApprovalHasTheAllowance()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedAsync(
            db,
            SeededApproval(Environment, T, questions: null, calls: null),
            SeededApproval(Environment, T - TimeSpan.FromDays(30), questions: 10, calls: 10),
            SeededApproval("production", T, questions: 10, calls: 10));

        await using var context = PostgresContainerFixture.NewContext(db);

        Assert.Null(await CostApprovals.FindMarketQuestionAllowanceAsync(context, Environment, T, CancellationToken.None));
        Assert.Null(await CostApprovals.FindSourceFilterAllowanceAsync(context, Environment, T, CancellationToken.None));
    }
}
