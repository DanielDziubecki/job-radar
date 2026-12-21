using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates offer_sources, the managed offer sources: identity id, display name, the unique generated archive key,
/// kind, URL, optional filter, enabled, created/updated times and the four nullable fetch-status columns. No foreign
/// key to raw_offers: the archive key is plain text there, so removing or replacing a source never deletes or rekeys
/// archived offers. Expand-only. Down drops only offer_sources.
/// </summary>
public partial class AddOfferSources : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "offer_sources",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                archive_key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                kind = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                url = table.Column<string>(type: "text", nullable: false),
                filter = table.Column<string>(type: "text", nullable: true),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                offers_read = table.Column<int>(type: "integer", nullable: true),
                failure_reason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offer_sources", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_offer_sources_archive_key",
            table: "offer_sources",
            column: "archive_key",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "offer_sources");
    }
}
