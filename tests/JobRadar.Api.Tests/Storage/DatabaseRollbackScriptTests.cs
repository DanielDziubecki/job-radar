using JobRadar.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Tests.Storage;

/// <summary>
/// Runs <c>scripts/db-rollback.sh</c> against a real Postgres holding a row in every table: whatever migration is
/// reverted, everything it dropped comes back. A new migration is covered without a new test, and fails
/// <see cref="TheSeedFillsEveryColumn"/> until the seed fills its columns.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DatabaseRollbackScriptTests(DatabaseRollbackFixture database) : IClassFixture<DatabaseRollbackFixture>
{
    /// <summary>Every migration a rollback can keep, <c>0</c> (none) included; the newest one has nothing to revert.</summary>
    public static TheoryData<string> Targets()
    {
        using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
        return new TheoryData<string>(context.Database.GetMigrations().SkipLast(1).Prepend("0"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task RevertAndRestoreBringBackEveryRowOfEveryTable(string keep)
    {
        var name = await database.CreateSeededAsync();
        var before = await database.ContentAsync(name);

        var backup = await database.RevertAsync(name, keep);
        Assert.Equal(keep == "0" ? [] : [keep], (await database.RowsAsync(name, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY 1")).TakeLast(1));
        Assert.NotEqual(before, await database.ContentAsync(name));

        await database.MigrateAsync(name);
        var restore = await database.RunAsync(name, "restore", backup);

        Assert.True(restore.ExitCode == 0, restore.Output);
        Assert.Equal(before, await database.ContentAsync(name));
        Assert.Empty(await database.RowsAsync("postgres", "SELECT datname FROM pg_database WHERE datname LIKE 'rollback_check_%'"));
    }

    [Fact]
    public async Task TheSeedFillsEveryColumn()
    {
        var name = await database.CreateSeededAsync();
        var columns = await database.RowsAsync(name, """
            SELECT format('SELECT %L WHERE NOT EXISTS (SELECT 1 FROM %I WHERE %I IS NOT NULL)', table_name || '.' || column_name, table_name, column_name)
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory'
            """);
        Assert.NotEmpty(columns);
        Assert.Empty(await database.RowsAsync(name, string.Join(" UNION ALL ", columns)));
    }
}
