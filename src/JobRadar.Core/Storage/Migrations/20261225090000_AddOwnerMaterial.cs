using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates owner_material, the owner's projects and notes: identity id, kind (a CHECK allows only 'Project' and
/// 'Note'), title (at most 200 characters), body and updated_at. Expand-only. Down drops only that table and the
/// stored material with it; every other table keeps its rows.
/// </summary>
public partial class AddOwnerMaterial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "owner_material",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                body = table.Column<string>(type: "text", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_owner_material", x => x.id);
                table.CheckConstraint("CK_owner_material_kind", "kind IN ('Project', 'Note')");
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "owner_material");
    }
}
