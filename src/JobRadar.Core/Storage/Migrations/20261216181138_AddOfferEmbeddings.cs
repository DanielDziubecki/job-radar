using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates offer_embeddings, the deduplication embedding per offer with the model that made it; Down drops only
/// that table, so every representative offer is embedded again (at LLM cost) on the next deduplication run.
/// </summary>
public partial class AddOfferEmbeddings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "offer_embeddings",
            columns: table => new
            {
                offer_id = table.Column<long>(type: "bigint", nullable: false),
                model = table.Column<string>(type: "text", nullable: false),
                text_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                vector = table.Column<float[]>(type: "real[]", nullable: false),
                embedded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offer_embeddings", x => x.offer_id);
                table.ForeignKey(
                    name: "FK_offer_embeddings_offers_offer_id",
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
            name: "offer_embeddings");
    }
}
