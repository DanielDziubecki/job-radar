using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates offer_extractions, the extraction outcome per raw offer; Down drops only that table (the extraction
/// state), which makes every raw offer due for extraction again.
/// </summary>
public partial class AddOfferExtractions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "offer_extractions",
            columns: table => new
            {
                raw_offer_id = table.Column<long>(type: "bigint", nullable: false),
                content_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                attempts = table.Column<int>(type: "integer", nullable: false),
                failure_reason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                cost_usd = table.Column<decimal>(type: "numeric", nullable: true),
                extracted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offer_extractions", x => x.raw_offer_id);
                table.ForeignKey(
                    name: "FK_offer_extractions_raw_offers_raw_offer_id",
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
            name: "offer_extractions");
    }
}
