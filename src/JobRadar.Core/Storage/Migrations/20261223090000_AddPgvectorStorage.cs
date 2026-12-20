using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the profile embedding storage (#115). The offer side of pgvector already exists: AddOfferSearchIndexes
/// (#126) created the extension and offer_embeddings.embedding vector(1536) with its HNSW index and sync
/// trigger, and that design stays. This migration only creates profile_embeddings, one row per
/// (profile_version, model) for the vector prefilter (#116); nothing writes it yet. Its embedding column is
/// dimensionless vector: the embedding model is configuration, so a fixed dimension would break when the
/// model changes. Expand-only: Down drops only profile_embeddings and keeps the vector extension, which
/// AddOfferSearchIndexes created and may predate it.
/// </summary>
public partial class AddPgvectorStorage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Idempotent: AddOfferSearchIndexes already created it; this keeps the migration self-contained.
        migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS vector;");

        migrationBuilder.CreateTable(
            name: "profile_embeddings",
            columns: table => new
            {
                profile_version = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                model = table.Column<string>(type: "text", nullable: false),
                text_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                embedding = table.Column<Vector>(type: "vector", nullable: false),
                embedded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_profile_embeddings", x => new { x.profile_version, x.model });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "profile_embeddings");
    }
}
