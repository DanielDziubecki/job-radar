using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the nullable offer_sources.read_plan (jsonb), a Board source's saved read plan (#263). Expand-only: every
/// existing row reads back null. Down drops only that column.
/// </summary>
public partial class AddBoardReadPlan : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "read_plan",
            table: "offer_sources",
            type: "jsonb",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "read_plan",
            table: "offer_sources");
    }
}
