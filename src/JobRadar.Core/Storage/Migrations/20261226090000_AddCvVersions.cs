using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds owner_cv.upload_id (uuid, not null, default gen_random_uuid(), which also backfills an existing CV) and
/// creates cv_versions: one tailored CV version per offer and CV upload (primary key (offer_id, upload_id)), with
/// status, the queued CV text snapshot, the Ready result and evidence, attempts, a failure code and queued_at; offer_id
/// cascades from offers. Expand-only: every other column and row is kept. Down drops cv_versions (the queued versions)
/// and the upload_id column only; the current CV and owner material keep their rows.
/// </summary>
public partial class AddCvVersions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "upload_id",
            table: "owner_cv",
            type: "uuid",
            nullable: false,
            defaultValueSql: "gen_random_uuid()");

        migrationBuilder.CreateTable(
            name: "cv_versions",
            columns: table => new
            {
                offer_id = table.Column<long>(type: "bigint", nullable: false),
                upload_id = table.Column<Guid>(type: "uuid", nullable: false),
                status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                source_text = table.Column<string>(type: "text", nullable: true),
                result_text = table.Column<string>(type: "text", nullable: true),
                evidence = table.Column<string>(type: "jsonb", nullable: true),
                attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                failure_reason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                queued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cv_versions", x => new { x.offer_id, x.upload_id });
                table.ForeignKey(
                    name: "FK_cv_versions_offers_offer_id",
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
            name: "cv_versions");

        migrationBuilder.DropColumn(
            name: "upload_id",
            table: "owner_cv");
    }
}
