using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates digests and digest_items, the record of which offers each digest listed. Down drops only those two
/// tables (digest_items first), so every offer counts as never shown again; the six offer tables keep their rows.
/// </summary>
public partial class AddDigests : Migration
{
    private static readonly string[] DigestItemDigestPositionColumns = ["digest_id", "position"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "digests",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                composed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                profile_version = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                offer_count = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_digests", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "digest_items",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                digest_id = table.Column<long>(type: "bigint", nullable: false),
                offer_id = table.Column<long>(type: "bigint", nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                score = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_digest_items", x => x.id);
                table.ForeignKey(
                    name: "FK_digest_items_digests_digest_id",
                    column: x => x.digest_id,
                    principalTable: "digests",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_digest_items_offers_offer_id",
                    column: x => x.offer_id,
                    principalTable: "offers",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_digest_items_digest_id_position",
            table: "digest_items",
            columns: DigestItemDigestPositionColumns,
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_digest_items_offer_id",
            table: "digest_items",
            column: "offer_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "digest_items");

        migrationBuilder.DropTable(
            name: "digests");
    }
}
