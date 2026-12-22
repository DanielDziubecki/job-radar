using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates application_helper_submits, one row per counted application helper submit (an id and its UTC time only,
/// indexed by time), and the nullable cost_approvals.application_helper_submits_per_month, the approved monthly
/// allowance (#297). Expand-only; existing approvals keep a null allowance. Down drops only the two.
/// </summary>
public partial class AddApplicationHelperSubmits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "application_helper_submits_per_month",
            table: "cost_approvals",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "application_helper_submits",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                submitted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_application_helper_submits", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_application_helper_submits_submitted_at",
            table: "application_helper_submits",
            column: "submitted_at");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "application_helper_submits");

        migrationBuilder.DropColumn(
            name: "application_helper_submits_per_month",
            table: "cost_approvals");
    }
}
