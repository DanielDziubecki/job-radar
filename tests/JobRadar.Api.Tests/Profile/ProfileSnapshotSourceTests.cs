using System.Security.Cryptography;
using System.Text;
using JobRadar.Api.Tests.Support;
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
        CountingCommandInterceptor? interceptor = null)
    {
        var settings = PrivateDataTestSettings.Open();
        settings["Profile:Path"] = profilePath ?? string.Empty;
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
