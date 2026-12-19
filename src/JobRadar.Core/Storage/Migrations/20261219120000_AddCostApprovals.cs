using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates cost_approvals, the worst-case monthly LLM cost approvals the worker's <c>cost-project</c> command records.
/// Down drops only that table, and with it every recorded approval; the nine other tables keep their rows.
/// </summary>
public partial class AddCostApprovals : Migration
{
    private static readonly string[] EnvironmentHashColumns = ["environment", "assumptions_hash"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "cost_approvals",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                environment = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                assumptions_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                projected_monthly_usd = table.Column<decimal>(type: "numeric", nullable: false),
                warning = table.Column<bool>(type: "boolean", nullable: false),
                breakdown = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cost_approvals", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_cost_approvals_environment_assumptions_hash",
            table: "cost_approvals",
            columns: EnvironmentHashColumns);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cost_approvals");
    }
}
