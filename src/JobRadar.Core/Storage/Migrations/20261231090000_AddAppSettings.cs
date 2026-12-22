using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates app_settings, the app's non-private settings (#229): one row (id checked to be 1) holding the language
/// ('pl' or 'en', checked) and when it was set. Seeds no row: a missing row means Polish. Expand-only. Down drops
/// only app_settings.
/// </summary>
public partial class AddAppSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "app_settings",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                language = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_app_settings", x => x.id);
                table.CheckConstraint("CK_app_settings_language", "language IN ('pl', 'en')");
                table.CheckConstraint("CK_app_settings_single_row", "id = 1");
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "app_settings");
    }
}
