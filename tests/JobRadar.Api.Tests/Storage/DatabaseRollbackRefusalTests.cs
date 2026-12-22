using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Tests.Storage;

/// <summary>What <c>scripts/db-rollback.sh</c> refuses, and that a refusal or a failed step changes nothing.</summary>
[Trait("Category", "Integration")]
public sealed class DatabaseRollbackRefusalTests(DatabaseRollbackFixture database) : IClassFixture<DatabaseRollbackFixture>
{
    private const string Profile = "SELECT preferences FROM owner_profile";
    private const string Sessions = "other sessions use";

    [Fact]
    public async Task RevertRefusesWhileAnotherSessionIsConnected()
    {
        var name = await database.CreateSeededAsync();
        await using var writer = await database.OpenAsync(name);

        await AssertRefusedUnchangedAsync(name, Sessions, await database.RunRevertAsync(name, "0", name));
    }

    [Fact]
    public async Task RevertRefusesWithoutTheTypedDatabaseName()
    {
        var name = await database.CreateSeededAsync();

        await AssertRefusedUnchangedAsync(name, "not confirmed", await database.RunRevertAsync(name, "0", "yes"));
    }

    [Fact]
    public async Task AFailingRevertIsRolledBackWhole()
    {
        var name = await database.CreateSeededAsync();
        var broken = RevertScript.Create("0") + "\nSELECT no_such_function();\n";

        await AssertRefusedUnchangedAsync(name, "rolled back", await database.RunRevertSqlAsync(name, broken, name));
    }

    [Fact]
    public async Task RevertRefusesSqlThatIsNotARevertScript()
    {
        var name = await database.CreateSeededAsync();

        await AssertRefusedUnchangedAsync(name, "revert-script", await database.RunRevertSqlAsync(name, "DROP TABLE owner_cv;", name));
    }

    [Fact]
    public async Task RestoreRefusesBeforeMigrateAndWhenADroppedTableHasNewRowsAndWhenTheBackupChanged()
    {
        var name = await database.CreateSeededAsync();
        var backup = await database.RevertAsync(name, "0");

        var early = await database.RunAsync(name, "restore", backup);
        Assert.NotEqual(0, early.ExitCode);
        Assert.Contains("migrate first", early.Output, StringComparison.Ordinal);

        await database.MigrateAsync(name);
        await database.ExecuteAsync(name, "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Note', 'new', 'new', now())");
        var occupied = await database.RunAsync(name, "restore", backup);
        Assert.NotEqual(0, occupied.ExitCode);
        Assert.Contains("owner_material already has 1 rows", occupied.Output, StringComparison.Ordinal);
        Assert.Empty(await database.RowsAsync(name, Profile));

        await database.ExecuteAsync(name, "DELETE FROM owner_material");
        await database.ShellAsync($"printf x >> '{backup}/database.dump'");
        var changed = await database.RunAsync(name, "restore", backup);
        Assert.NotEqual(0, changed.ExitCode);
        Assert.Contains("has changed since", changed.Output, StringComparison.Ordinal);
        Assert.Empty(await database.RowsAsync(name, Profile));
    }

    [Fact]
    public async Task ACvReplacedAfterTheRevertKeepsItsOwnUploadId()
    {
        var name = await database.CreateSeededAsync();
        var uploadId = "SELECT upload_id::text FROM owner_cv";
        var old = await database.RowsAsync(name, uploadId);
        var backup = await database.RevertAsync(name, "AddOwnerMaterial");
        await database.ExecuteAsync(name, "UPDATE owner_cv SET file_name = 'newer.pdf'");
        await database.MigrateAsync(name);
        var fresh = await database.RowsAsync(name, uploadId);

        var restore = await database.RunAsync(name, "restore", backup);

        Assert.True(restore.ExitCode == 0, restore.Output);
        Assert.Contains("owner_cv: 1 row(s) changed or deleted since the backup", restore.Output, StringComparison.Ordinal);
        Assert.Equal(fresh, await database.RowsAsync(name, uploadId));
        Assert.NotEqual(old, fresh);
    }

    [Fact]
    public async Task ARestoreThatCannotLoadEverythingWritesNothing()
    {
        var name = await database.CreateSeededAsync();
        var backup = await database.RevertAsync(name, "AddOfferScores");
        // The digest item that comes back points at this offer.
        await database.ExecuteAsync(name, "DELETE FROM offers");
        await database.MigrateAsync(name);

        var restore = await database.RunAsync(name, "restore", backup);

        Assert.NotEqual(0, restore.ExitCode);
        Assert.Contains("rolled back", restore.Output, StringComparison.Ordinal);
        Assert.Equal(["0"], await database.RowsAsync(name, "SELECT count(*)::text FROM digests"));
        Assert.Empty(await database.RowsAsync(name, Profile));
    }

    [Theory]
    [InlineData("NoSuchMigration")]
    [InlineData("")]
    public void AnUnknownMigrationHasNoScript(string keep) => Assert.Null(RevertScript.Create(keep));

    private async Task AssertRefusedUnchangedAsync(string name, string reason, (long ExitCode, string Output) run)
    {
        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(reason, run.Output, StringComparison.Ordinal);
        Assert.NotEmpty(await database.RowsAsync(name, Profile));
        await using var context = PostgresContainerFixture.NewContext(await database.ConnectionStringAsync(name));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }
}
