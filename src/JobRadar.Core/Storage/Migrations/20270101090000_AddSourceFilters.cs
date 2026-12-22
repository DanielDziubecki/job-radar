using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates source_filters, the saved filters (#290), and the nullable offer_sources.filter_id with a restricting
/// foreign key. Turns today's board-source filters into saved filters: every JustJoinIt or NoFluffJobs source with a
/// filter and criteria gets the filter whose sentence equals its filter and whose criteria equal its criteria with
/// each criterion's 'boardField' key removed (order kept), compared as jsonb. Groups are named 'Filter 1', 'Filter 2',
/// … in order of their lowest source id. The sources keep their own filter and criteria. Expand-only. Down drops
/// only filter_id and source_filters.
/// </summary>
public partial class AddSourceFilters : Migration
{
    /// <summary>A board source's criteria with the 'boardField' key removed from each criterion, in the same order.</summary>
    private const string StrippedCriteria =
        """
        jsonb_set(s.criteria, '{criteria}', coalesce((
            SELECT jsonb_agg(CASE WHEN jsonb_typeof(e.elem) = 'object' THEN e.elem - 'boardField' ELSE e.elem END ORDER BY e.ord)
            FROM jsonb_array_elements(s.criteria -> 'criteria') WITH ORDINALITY AS e(elem, ord)), '[]'::jsonb))
        """;

    /// <summary>The board sources that get a saved filter.</summary>
    private const string BoardSources =
        "s.kind IN ('JustJoinIt', 'NoFluffJobs') AND s.filter IS NOT NULL AND s.criteria IS NOT NULL "
        + "AND jsonb_typeof(s.criteria -> 'criteria') = 'array'";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "source_filters",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                sentence = table.Column<string>(type: "text", nullable: false),
                criteria = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_source_filters", x => x.id);
            });

        migrationBuilder.AddColumn<long>(
            name: "filter_id",
            table: "offer_sources",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_offer_sources_filter_id",
            table: "offer_sources",
            column: "filter_id");

        migrationBuilder.AddForeignKey(
            name: "FK_offer_sources_source_filters_filter_id",
            table: "offer_sources",
            column: "filter_id",
            principalTable: "source_filters",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.Sql(
            $"""
            INSERT INTO source_filters (name, sentence, criteria, created_at, updated_at)
            SELECT 'Filter ' || row_number() OVER (ORDER BY g.first_id), g.sentence, g.criteria, now(), now()
            FROM (
                SELECT s.filter AS sentence, {StrippedCriteria} AS criteria, min(s.id) AS first_id
                FROM offer_sources s
                WHERE {BoardSources}
                GROUP BY 1, 2
            ) g
            ORDER BY g.first_id;
            """);

        migrationBuilder.Sql(
            $"""
            UPDATE offer_sources s SET filter_id = f.id
            FROM source_filters f
            WHERE {BoardSources} AND f.sentence = s.filter AND f.criteria = {StrippedCriteria};
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_offer_sources_source_filters_filter_id",
            table: "offer_sources");

        migrationBuilder.DropIndex(
            name: "IX_offer_sources_filter_id",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "filter_id",
            table: "offer_sources");

        migrationBuilder.DropTable(
            name: "source_filters");
    }
}
