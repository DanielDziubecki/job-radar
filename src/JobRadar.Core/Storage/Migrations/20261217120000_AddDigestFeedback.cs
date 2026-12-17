using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates digest_feedback, the 👍/👎 rating per digest item (deleted with its item). Down drops only that table,
/// and with it every stored rating; the eight other tables keep their rows.
/// </summary>
public partial class AddDigestFeedback : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "digest_feedback",
            columns: table => new
            {
                digest_item_id = table.Column<long>(type: "bigint", nullable: false),
                vote = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_digest_feedback", x => x.digest_item_id);
                table.ForeignKey(
                    name: "FK_digest_feedback_digest_items_digest_item_id",
                    column: x => x.digest_item_id,
                    principalTable: "digest_items",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "digest_feedback");
    }
}
