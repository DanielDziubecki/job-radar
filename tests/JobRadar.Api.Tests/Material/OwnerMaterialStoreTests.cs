using JobRadar.Api.Tests.Support;
using JobRadar.Core.Material;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace JobRadar.Api.Tests.Material;

/// <summary>
/// #136 AC13: every OwnerMaterialStore method checks the private-data guard against the database the context
/// targets before any command runs: a closed guard and a LocalDevelopment guard over a non-local database both
/// throw PrivateDataLockedException with their reason and run nothing. An undefined kind is refused before any
/// command too.
/// </summary>
public sealed class OwnerMaterialStoreTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedEveryStoreMethodThrowsTheLockBeforeAnyDatabaseCommand()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        await using var context = Context(db, commands);
        var guard = Guard(db, new NamedHostEnvironment(Environments.Production), FixedEnvironmentVariables.Production());

        await AssertEveryMethodLocked(PrivateDataLockReason.Production, guard, context);

        Assert.Equal(0, commands.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InLocalDevelopmentEveryStoreMethodRefusesANonLocalDatabaseBeforeAnyDatabaseCommand()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // A remote target (TEST-NET, never reachable) the context holds while the guard opened in local mode.
        var remote = new NpgsqlConnectionStringBuilder(db) { Host = "192.0.2.10", Timeout = 1 }.ConnectionString;
        var commands = new CountingCommandInterceptor();
        await using var context = Context(remote, commands);
        var guard = Guard(db, new NamedHostEnvironment(Environments.Development), new FixedEnvironmentVariables());
        Assert.Equal(PrivateDataMode.LocalDevelopment, guard.Evaluate().Mode);

        await AssertEveryMethodLocked(PrivateDataLockReason.ConflictingSignals, guard, context);

        Assert.Equal(0, commands.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SaveAsyncRefusesAnUndefinedKindBeforeAnyDatabaseCommand()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var commands = new CountingCommandInterceptor();
        await using var context = Context(db, commands);
        var guard = Guard(db, new NamedHostEnvironment(Environments.Development), new FixedEnvironmentVariables());
        Assert.Equal(PrivateDataMode.LocalDevelopment, guard.Evaluate().Mode);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => OwnerMaterialStore.SaveAsync(
            guard, context, null, (OwnerMaterialKind)99, "Fictional title.", "Fictional body.", DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(0, commands.Count);
    }

    private static async Task AssertEveryMethodLocked(PrivateDataLockReason reason, PrivateDataGuard guard, OfferDbContext context)
    {
        var list = await Assert.ThrowsAsync<PrivateDataLockedException>(() => OwnerMaterialStore.ListAsync(guard, context, CancellationToken.None));
        var find = await Assert.ThrowsAsync<PrivateDataLockedException>(() => OwnerMaterialStore.FindAsync(guard, context, 1, CancellationToken.None));
        var save = await Assert.ThrowsAsync<PrivateDataLockedException>(() => OwnerMaterialStore.SaveAsync(guard, context, null, OwnerMaterialKind.Project, "Fictional title.", "Fictional body.", DateTimeOffset.UtcNow, CancellationToken.None));
        var delete = await Assert.ThrowsAsync<PrivateDataLockedException>(() => OwnerMaterialStore.DeleteAsync(guard, context, 1, CancellationToken.None));
        Assert.All([list, find, save, delete], error => Assert.Equal(reason, error.Reason));
    }

    private static PrivateDataGuard Guard(string connectionString, IHostEnvironment host, IEnvironmentVariableReader environment)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:JobRadar"] = connectionString })
            .Build();
        return new PrivateDataGuard(environment, configuration, host);
    }

    private static OfferDbContext Context(string connectionString, CountingCommandInterceptor commands) =>
        new(new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql(connectionString).AddInterceptors(commands).Options);
}
