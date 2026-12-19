using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates owner_profile, the owner's preferences, hard filters and profile version: at most one row (id = 1, a CHECK).
/// Expand-only. Down drops only that table, and with it the saved preferences (back it up before rolling back past this
/// migration); the ten other tables keep their rows.
/// </summary>
public partial class AddOwnerProfile : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "owner_profile",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                preferences = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: false),
                hard_filters = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                version = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_owner_profile", x => x.id);
                table.CheckConstraint("CK_owner_profile_single_row", "id = 1");
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "owner_profile");
    }
}
