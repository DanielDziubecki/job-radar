using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage;

/// <summary>
/// The SQL that reverts the database to an earlier migration: the <c>Down</c> of every newer one, newest first. It is
/// built from the compiled migrations and never connects. <c>scripts/db-rollback.sh</c> runs it, after a proven backup.
/// </summary>
public static class RevertScript
{
    /// <summary>The first line of every script; <c>db-rollback.sh</c> refuses a file without it.</summary>
    public const string Header = "-- job-radar revert script: ";

    /// <summary>
    /// The script that keeps <paramref name="keep"/> (a migration's id or name; <c>0</c> keeps none) and reverts every
    /// newer migration, or null when no migration has that name. Each step checks the history table first, so migrations
    /// that were never applied are skipped. It holds no transaction of its own: the caller runs it in one.
    /// </summary>
    public static string? Create(string keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        using var context = new OfferDbContextDesignTimeFactory().CreateDbContext([]);
        var migrations = context.Database.GetMigrations().ToList();
        var target = keep == Migration.InitialDatabase
            ? keep
            : migrations.Find(id => id == keep || id[(id.IndexOf('_', StringComparison.Ordinal) + 1)..] == keep);
        if (target is null)
        {
            return null;
        }

        var sql = context.GetService<IMigrator>().GenerateScript(
            migrations[^1], target, MigrationsSqlGenerationOptions.Idempotent | MigrationsSqlGenerationOptions.NoTransactions);
        return $"{Header}{(target == Migration.InitialDatabase ? "keeps no migration" : $"keeps {target} and older")}\n{sql}";
    }
}
