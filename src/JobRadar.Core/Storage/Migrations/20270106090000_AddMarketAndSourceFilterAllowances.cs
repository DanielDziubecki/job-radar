using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the nullable cost_approvals.market_questions_per_month and cost_approvals.source_filter_calls_per_month, the
/// approved monthly /ask question and source-filter call allowances (#299). Expand-only; existing approvals keep null
/// allowances. Down drops only the two columns.
/// </summary>
public partial class AddMarketAndSourceFilterAllowances : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "market_questions_per_month",
            table: "cost_approvals",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "source_filter_calls_per_month",
            table: "cost_approvals",
            type: "bigint",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "source_filter_calls_per_month",
            table: "cost_approvals");

        migrationBuilder.DropColumn(
            name: "market_questions_per_month",
            table: "cost_approvals");
    }
}
