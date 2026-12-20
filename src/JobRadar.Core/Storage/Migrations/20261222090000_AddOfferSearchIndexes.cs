using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the offer search indexes (M1-T2, #126). Enables the pgvector extension and adds
/// offer_embeddings.embedding vector(1536) with an HNSW cosine index, backfilled from the real[] vector and kept
/// current by a BEFORE INSERT OR UPDATE OF vector trigger (rows of any other length get NULL). Adds
/// offers.search_vector, a stored generated tsvector over title, company and skills in the 'simple' configuration,
/// with a GIN index. The real[] vector stays the source of truth; no application write path changes. Expand-only:
/// Down drops the indexes, trigger, functions and columns, keeps every row and leaves the extension installed
/// (an operator who wants it gone runs DROP EXTENSION vector by hand after the revert).
/// </summary>
public partial class AddOfferSearchIndexes : Migration
{
    /// <summary>
    /// The generated expression this migration creates, frozen at migration time: a later change to
    /// <see cref="OfferDbContext.SearchVectorSql"/> must not rewrite what this migration builds on a fresh
    /// install. A change to the live expression needs its own migration.
    /// </summary>
    private const string SearchVectorExpression =
        "setweight(to_tsvector('simple', coalesce(title, '')), 'A') || "
        + "setweight(to_tsvector('simple', coalesce(company, '')), 'B') || "
        + "setweight(to_tsvector('simple', coalesce(offer_search_skills_text(required_skills), '')), 'C') || "
        + "setweight(to_tsvector('simple', coalesce(offer_search_skills_text(nice_to_have_skills), '')), 'C')";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS vector;");

        migrationBuilder.Sql(
            $"ALTER TABLE offer_embeddings ADD COLUMN embedding vector({OfferEmbedding.SearchDimensions});");

        migrationBuilder.Sql($"""
            CREATE FUNCTION sync_offer_embedding_vector() RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                IF NEW.vector IS NOT NULL AND cardinality(NEW.vector) = {OfferEmbedding.SearchDimensions} THEN
                    NEW.embedding := NEW.vector::vector;
                ELSE
                    NEW.embedding := NULL;
                END IF;
                RETURN NEW;
            END;
            $$;
            """);

        migrationBuilder.Sql("""
            CREATE TRIGGER offer_embeddings_sync_vector
            BEFORE INSERT OR UPDATE OF vector ON offer_embeddings
            FOR EACH ROW EXECUTE FUNCTION sync_offer_embedding_vector();
            """);

        // The trigger fires on UPDATE OF vector only, so this backfill of embedding does not fire it again.
        migrationBuilder.Sql($"""
            UPDATE offer_embeddings SET embedding = vector::vector
            WHERE vector IS NOT NULL AND cardinality(vector) = {OfferEmbedding.SearchDimensions};
            """);

        migrationBuilder.Sql("""
            CREATE INDEX "IX_offer_embeddings_embedding" ON offer_embeddings USING hnsw (embedding vector_cosine_ops);
            """);

        // array_to_string is not immutable, so a generated column needs this IMMUTABLE wrapper.
        migrationBuilder.Sql("""
            CREATE FUNCTION offer_search_skills_text(skills text[]) RETURNS text
            LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
            AS $$ SELECT array_to_string(skills, ' ') $$;
            """);

        migrationBuilder.Sql($"""
            ALTER TABLE offers ADD COLUMN search_vector tsvector
            GENERATED ALWAYS AS ({SearchVectorExpression}) STORED;
            """);

        migrationBuilder.Sql("""
            CREATE INDEX "IX_offers_search_vector" ON offers USING gin (search_vector);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX "IX_offers_search_vector";""");
        migrationBuilder.Sql("ALTER TABLE offers DROP COLUMN search_vector;");
        migrationBuilder.Sql("DROP FUNCTION offer_search_skills_text(text[]);");
        migrationBuilder.Sql("""DROP INDEX "IX_offer_embeddings_embedding";""");
        migrationBuilder.Sql("DROP TRIGGER offer_embeddings_sync_vector ON offer_embeddings;");
        migrationBuilder.Sql("DROP FUNCTION sync_offer_embedding_vector();");
        migrationBuilder.Sql("ALTER TABLE offer_embeddings DROP COLUMN embedding;");
    }
}
