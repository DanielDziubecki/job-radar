using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the storage for source criteria (M1-T2): the nullable columns offer_sources.criteria (jsonb),
/// offer_sources.run_requested_at (timestamptz) and digest_items.criteria_marks (jsonb), and the table
/// offer_criteria_checks, keyed by raw_offer_id with a restricting foreign key to raw_offers: content hash, outcome,
/// verdicts (jsonb), reason code, cost and check time. Expand-only: existing rows keep their values, with the new
/// columns null. Down drops exactly those three columns and the table.
/// </summary>
public partial class AddSourceCriteria : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "criteria",
            table: "offer_sources",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "run_requested_at",
            table: "offer_sources",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "criteria_marks",
            table: "digest_items",
            type: "jsonb",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "offer_criteria_checks",
            columns: table => new
            {
                raw_offer_id = table.Column<long>(type: "bigint", nullable: false),
                content_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                outcome = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                verdicts = table.Column<string>(type: "jsonb", nullable: true),
                reason_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                cost_usd = table.Column<decimal>(type: "numeric", nullable: true),
                checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offer_criteria_checks", x => x.raw_offer_id);
                table.ForeignKey(
                    name: "FK_offer_criteria_checks_raw_offers_raw_offer_id",
                    column: x => x.raw_offer_id,
                    principalTable: "raw_offers",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "offer_criteria_checks");

        migrationBuilder.DropColumn(
            name: "criteria_marks",
            table: "digest_items");

        migrationBuilder.DropColumn(
            name: "run_requested_at",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "criteria",
            table: "offer_sources");
    }
}
