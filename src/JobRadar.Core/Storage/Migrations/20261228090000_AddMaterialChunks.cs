using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates material_chunks, the embedded chunks of the owner's CV and material (#137): identity id, source kind
/// ('Cv' or 'Material', checked), source id, ordinal, text, text hash, the embedding model, the embedding as real[]
/// and the embedding time, with a unique key on (source_kind, source_id, ordinal). No foreign key: source_id points
/// at owner_cv or owner_material by kind, and the indexer removes orphans. Expand-only. Down drops only material_chunks.
/// </summary>
public partial class AddMaterialChunks : Migration
{
    private static readonly string[] SourceOrdinalColumns = ["source_kind", "source_id", "ordinal"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "material_chunks",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                source_kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                source_id = table.Column<long>(type: "bigint", nullable: false),
                ordinal = table.Column<int>(type: "integer", nullable: false),
                text = table.Column<string>(type: "text", nullable: false),
                text_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                model = table.Column<string>(type: "text", nullable: false),
                embedding = table.Column<float[]>(type: "real[]", nullable: false),
                embedded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_material_chunks", x => x.id);
                table.CheckConstraint("CK_material_chunks_source_kind", "source_kind IN ('Cv', 'Material')");
            });

        migrationBuilder.CreateIndex(
            name: "IX_material_chunks_source_kind_source_id_ordinal",
            table: "material_chunks",
            columns: SourceOrdinalColumns,
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "material_chunks");
    }
}
