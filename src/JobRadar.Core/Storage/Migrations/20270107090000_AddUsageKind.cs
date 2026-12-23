using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds application_helper_submits.kind, the kind of counted use (#300): 'application_helper' (the default, so every
/// existing row and the running helper stay correct) or 'market_question' for /ask. Expand-only. Down drops only the
/// column.
/// </summary>
public partial class AddUsageKind : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "kind",
            table: "application_helper_submits",
            type: "text",
            nullable: false,
            defaultValue: "application_helper");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "kind",
            table: "application_helper_submits");
    }
}
