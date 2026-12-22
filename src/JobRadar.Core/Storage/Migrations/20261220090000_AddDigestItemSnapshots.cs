using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the publication snapshot to digest_items: six nullable columns (title, company, url, salary_ranges jsonb,
/// reason, gaps text[]) the composer fills when it records a digest and never updates. Expand-only: existing rows keep
/// their values and get NULLs (a NULL title marks a pre-snapshot item). Down drops only these six columns, and with
/// them the snapshots of every item composed since (see docs/runbooks/database-rollback.md, "Reverting AddDigestItemSnapshots", for
/// saving and restoring them); every other column and table keeps its rows.
/// </summary>
public partial class AddDigestItemSnapshots : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "title",
            table: "digest_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "company",
            table: "digest_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "url",
            table: "digest_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "salary_ranges",
            table: "digest_items",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "reason",
            table: "digest_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string[]>(
            name: "gaps",
            table: "digest_items",
            type: "text[]",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "gaps",
            table: "digest_items");

        migrationBuilder.DropColumn(
            name: "reason",
            table: "digest_items");

        migrationBuilder.DropColumn(
            name: "salary_ranges",
            table: "digest_items");

        migrationBuilder.DropColumn(
            name: "url",
            table: "digest_items");

        migrationBuilder.DropColumn(
            name: "company",
            table: "digest_items");

        migrationBuilder.DropColumn(
            name: "title",
            table: "digest_items");
    }
}
