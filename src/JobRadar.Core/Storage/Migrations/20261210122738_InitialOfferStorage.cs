using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>Creates raw_offers, offers and offer_salary_ranges; Down drops them (and their data).</summary>
public partial class InitialOfferStorage : Migration
{
    private static readonly string[] SalaryRangeOfferPositionColumns = ["offer_id", "position"];
    private static readonly string[] RawOfferSourceExternalIdColumns = ["source", "external_id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "raw_offers",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                external_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                fetched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                payload = table.Column<string>(type: "text", nullable: false),
                content_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_raw_offers", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "offers",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                raw_offer_id = table.Column<long>(type: "bigint", nullable: false),
                title = table.Column<string>(type: "text", nullable: false),
                url = table.Column<string>(type: "text", nullable: false),
                company = table.Column<string>(type: "text", nullable: true),
                seniority = table.Column<string>(type: "text", nullable: true),
                contract_types = table.Column<string[]>(type: "text[]", nullable: false),
                work_mode = table.Column<string>(type: "text", nullable: true),
                locations = table.Column<string[]>(type: "text[]", nullable: false),
                required_skills = table.Column<string[]>(type: "text[]", nullable: false),
                nice_to_have_skills = table.Column<string[]>(type: "text[]", nullable: false),
                posted_date = table.Column<DateOnly>(type: "date", nullable: true),
                dedup_group_id = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offers", x => x.id);
                table.ForeignKey(
                    name: "FK_offers_raw_offers_raw_offer_id",
                    column: x => x.raw_offer_id,
                    principalTable: "raw_offers",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "offer_salary_ranges",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                offer_id = table.Column<long>(type: "bigint", nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                contract_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                min = table.Column<decimal>(type: "numeric", nullable: false),
                max = table.Column<decimal>(type: "numeric", nullable: true),
                currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                period = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_offer_salary_ranges", x => x.id);
                table.ForeignKey(
                    name: "FK_offer_salary_ranges_offers_offer_id",
                    column: x => x.offer_id,
                    principalTable: "offers",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_offer_salary_ranges_offer_id_position",
            table: "offer_salary_ranges",
            columns: SalaryRangeOfferPositionColumns,
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_offers_dedup_group_id",
            table: "offers",
            column: "dedup_group_id");

        migrationBuilder.CreateIndex(
            name: "IX_offers_raw_offer_id",
            table: "offers",
            column: "raw_offer_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_raw_offers_source_external_id",
            table: "raw_offers",
            columns: RawOfferSourceExternalIdColumns,
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "offer_salary_ranges");

        migrationBuilder.DropTable(
            name: "offers");

        migrationBuilder.DropTable(
            name: "raw_offers");
    }
}
