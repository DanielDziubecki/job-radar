using System.Security.Cryptography;
using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Profile;

/// <summary>
/// The per-run snapshot source against a real Postgres database: the owner_profile row first (profile.md is then never
/// opened), the profile.md fallback, "no profile" when there is neither, and a malformed file that fails the snapshot.
/// </summary>
public sealed class ProfileSnapshotSourceTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jobradar-snapshot-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASavedRowIsTheSnapshotWithItsVersionNoDealBreakersAndTheFileIsNeverOpened()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var path = WriteValidProfile();
        var saved = await SaveAsync(db, "Fictional preferences: teams that ship retrieval features.");
        var reads = new CountingReader();
        await using var services = BuildServices(db, path, reads);

        var snapshot = await services.GetRequiredService<IProfileSnapshotSource>().TakeAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(ProfileSource.Database, snapshot.Source);
        Assert.Equal(saved.Version, snapshot.Version);
        Assert.Empty(snapshot.Profile.DealBreakers);
        Assert.Equal("Fictional preferences: teams that ship retrieval features.\n", snapshot.PreferencesText);
        Assert.Equal(0, reads.Reads);
        Assert.True(services.GetRequiredService<ProfileRedactionState>().Matcher.Matches(saved.Preferences));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoRowTheProfileFileIsTheSnapshotVersionedByTheSha256OfItsBytes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var path = WriteValidProfile();
        var reads = new CountingReader();
        await using var services = BuildServices(db, path, reads);

        var snapshot = await services.GetRequiredService<IProfileSnapshotSource>().TakeAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(ProfileSource.File, snapshot.Source);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path))), snapshot.Version);
        Assert.Equal("- Quiet fictional teams\n", snapshot.PreferencesText);
        Assert.Single(snapshot.Profile.DealBreakers);
        Assert.Equal(1, reads.Reads);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNeitherARowNorAProfilePathThereIsNoProfile()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var reads = new CountingReader();
        await using var services = BuildServices(db, profilePath: null, reads);

        var snapshot = await services.GetRequiredService<IProfileSnapshotSource>().TakeAsync(CancellationToken.None);

        Assert.Null(snapshot);
        Assert.Equal(0, reads.Reads);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoRowAMalformedProfileFileFailsTheSnapshotWithAProfileLoadException()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var path = Path.Combine(_directory, "malformed.md");
        await File.WriteAllTextAsync(path, "## CV summary\nOswin Tarrow (fictional) charts imaginary tides.\n## Must-haves\nnot a bullet\n");
        await using var services = BuildServices(db, path, new CountingReader());

        var error = await Assert.ThrowsAsync<ProfileLoadException>(
            () => services.GetRequiredService<IProfileSnapshotSource>().TakeAsync(CancellationToken.None));

        Assert.Equal(FileProfileProvider.MalformedReason, error.Reason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedTheSnapshotIsRefusedBeforeAnyCommandOrFileRead()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SaveAsync(db, "Fictional preferences that stay locked.");
        var reads = new CountingReader();
        var commands = new CountingCommandInterceptor();
        await using var services = BuildServices(db, WriteValidProfile(), reads, open: false, interceptor: commands);

        var error = await Assert.ThrowsAsync<PrivateDataLockedException>(
            () => services.GetRequiredService<IProfileSnapshotSource>().TakeAsync(CancellationToken.None));

        Assert.Equal(PrivateDataLockReason.Production, error.Reason);
        Assert.Equal(0, commands.Count);
        Assert.Equal(0, reads.Reads);
    }

    // ---- M1-T8 AC5: the language is not part of the profile version ------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task SwitchingTheLanguageLeavesTheSnapshotVersionAndInputModeUnchanged(bool cvBacked)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SaveAsync(db, "Fictional preferences: teams that ship retrieval features.");
        var settings = ApprovableSettings();
        await using var services = BuildServices(db, WriteValidProfile(), new CountingReader(), extraSettings: settings);
        if (cvBacked)
        {
            await using var context = PostgresContainerFixture.NewContext(db);
            context.OwnerCvs.Add(OwnerCv.Create(Encoding.UTF8.GetBytes("fictional cv file"), "fictional.pdf", CvContentType.Pdf, "Fictional CV: restores imaginary barometers.", DateTimeOffset.UtcNow));
            var configuration = services.GetRequiredService<IConfiguration>();
            var projection = Core.Cost.CostProjection.Evaluate(configuration);
            Assert.True(projection.Approved, projection.Reason);
            context.CostApprovals.Add(new CostApproval(
                CostApprovals.EnvironmentOf(configuration, Environments.Production), Assert.IsType<string>(projection.AssumptionsHash),
                projection.MonthlyUsd, projection.Warning, "[]", DateTimeOffset.UtcNow.AddMinutes(-1)));
            await context.SaveChangesAsync();
        }

        await SetLanguageAsync(db, AppLanguage.En);
        var source = services.GetRequiredService<IProfileSnapshotSource>();
        var before = Assert.IsType<ProfileSnapshot>(await source.TakeAsync(CancellationToken.None));
        await SetLanguageAsync(db, AppLanguage.Pl);

        var after = Assert.IsType<ProfileSnapshot>(await source.TakeAsync(CancellationToken.None));

        Assert.Equal(cvBacked ? RankingInputMode.CvBacked : RankingInputMode.Fallback, before.InputMode);
        Assert.Equal((before.Version, before.InputMode), (after.Version, after.InputMode));
    }

    private static async Task SetLanguageAsync(string db, AppLanguage language)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        await new AppSettingsStore(context).SetLanguageAsync(language, CancellationToken.None);
    }

    /// <summary>Pinned synthetic models, limits, volumes and complete prices the cost projection approves.</summary>
    private static Dictionary<string, string?> ApprovableSettings() => new()
    {
        ["Llm:Steps:Extraction:Model"] = "synthetic/extract-pinned",
        ["Llm:Steps:Ranking:Model"] = "synthetic/rank-pinned",
        ["Llm:Embeddings:Model"] = "synthetic/embed-pinned",
        ["Llm:Limits:Extraction:MaxInputTokens"] = "10000",
        ["Llm:Limits:Extraction:MaxOutputTokens"] = "1000",
        ["Llm:Limits:Ranking:MaxInputTokens"] = "20000",
        ["Llm:Limits:Ranking:MaxOutputTokens"] = "500",
        ["Llm:Limits:Embeddings:MaxInputTokens"] = "2000",
        ["Llm:Limits:Embeddings:MaxBatchSize"] = "16",
        [Core.Cost.CostProjection.Volumes.ExtractedOffersPerDay] = "20",
        [Core.Cost.CostProjection.Volumes.RankedOffersPerDay] = "10",
        [Core.Cost.CostProjection.Volumes.EmbeddedInputsPerDay] = "45",
        [Core.Cost.CostProjection.Volumes.CvReplacementsPerMonth] = "2",
        [Core.Cost.CostProjection.Volumes.OffersRescoredPerCvReplacement] = "5",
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
        ["CostProjection:Prices:2:Model"] = "synthetic/embed-pinned",
        ["CostProjection:Prices:2:InputUsdPerMillionTokens"] = "0.02",
        ["CostProjection:Prices:2:RequestOverheadTokens"] = "100",
        ["CostProjection:Prices:2:RequestUsd"] = "0.001",
        ["CostProjection:Prices:2:TokenBound"] = "utf8-bytes",
        ["CostProjection:Prices:2:Coverage"] = "all-charges",
    };

    private string WriteValidProfile()
    {
        var path = Path.Combine(_directory, $"profile-{Guid.NewGuid():N}.md");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(
            "## CV summary\nLinnea Hollowell (fictional) restores imaginary barometers.\n\n"
            + "## Must-haves\n- Ranking work\n\n## Deal-breakers\n- skill: COBOL\n\n## Preferences\n- Quiet fictional teams\n"));
        return path;
    }

    private static async Task<OwnerProfile> SaveAsync(string db, string preferences)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await OwnerProfileStore.SaveAsync(context, preferences, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private static ServiceProvider BuildServices(
        string connectionString,
        string? profilePath,
        CountingReader reader,
        bool open = true,
        CountingCommandInterceptor? interceptor = null,
        Dictionary<string, string?>? extraSettings = null)
    {
        var settings = PrivateDataTestSettings.Open();
        settings["Profile:Path"] = profilePath ?? string.Empty;
        foreach (var (key, value) in extraSettings ?? [])
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddSingleton<IEnvironmentVariableReader>(open ? FixedEnvironmentVariables.Staging() : FixedEnvironmentVariables.Production());
        services.AddSingleton<IProfileFileReader>(reader);
        services.AddSingleton<ProfileRedactionState>();
        services.AddJobRadarProfile(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>The file-opening seam: counts every physical read of profile.md.</summary>
    private sealed class CountingReader : IProfileFileReader
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public byte[] ReadBounded(string path)
        {
            Interlocked.Increment(ref _reads);
            return new ProfileFileReader().ReadBounded(path);
        }
    }
}
