using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates offer_scores, the ranking outcome per offer and profile version with the content hash it was scored
/// from; Down drops only that table, so every passing offer is scored again (at LLM cost) on the next ranking run.
/// </summary>
public partial class AddOfferScores : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "offer_scores",
            columns: table => new
            {
                offer_id = table.Column<long>(type: "bigint", nullable: false),
                profile_version = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                content_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                score = table.Column<int>(type: "integer", nullable: true),
                reason = table.Column<string>(type: "text", nullable: true),
                gaps = table.Column<string[]>(type: "text[]", nullable: true),
                attempts = table.Column<int>(type: "integer", nullable: false),
                failure_reason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                cost_usd = table.Column<decimal>(type: "numeric", nullable: true),
                scored_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offer_scores", x => new { x.offer_id, x.profile_version });
                table.ForeignKey(
                    name: "FK_offer_scores_offers_offer_id",
                    column: x => x.offer_id,
                    principalTable: "offers",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "offer_scores");
    }
}
