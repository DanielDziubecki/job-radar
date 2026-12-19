using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates owner_cv, the owner's one current CV: bytes, file name, extracted text, type, size, SHA-256 and upload time;
/// at most one row (id = 1, a CHECK). Expand-only. Down drops only that table, and with it the stored CV (back it up or
/// re-upload the CV after rolling back past this migration); every other table keeps its rows.
/// </summary>
public partial class AddOwnerCv : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "owner_cv",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                content = table.Column<byte[]>(type: "bytea", nullable: false),
                file_name = table.Column<string>(type: "text", nullable: false),
                extracted_text = table.Column<string>(type: "text", nullable: false),
                content_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                size_bytes = table.Column<long>(type: "bigint", nullable: false),
                sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                uploaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_owner_cv", x => x.id);
                table.CheckConstraint("CK_owner_cv_single_row", "id = 1");
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "owner_cv");
    }
}
