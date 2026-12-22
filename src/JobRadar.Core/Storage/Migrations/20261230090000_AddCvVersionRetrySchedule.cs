using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds cv_versions.next_attempt_at (timestamptz, nullable): the earliest time a Failed version that still holds its
/// snapshot may be tried again (#181). Expand-only: existing rows keep every value and get null, and inserts that do
/// not name the column still work. Down drops only next_attempt_at.
/// </summary>
public partial class AddCvVersionRetrySchedule : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "next_attempt_at",
            table: "cv_versions",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "next_attempt_at",
            table: "cv_versions");
    }
}
