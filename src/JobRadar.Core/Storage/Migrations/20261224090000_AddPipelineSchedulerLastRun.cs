using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds pipeline_scheduler.last_run_started_at: when the last due scheduled run started processing (even one then
/// skipped while paused), null until the first due run. The staging check (#72) reads it through `scheduler status`
/// to prove no scheduled run happened during the check. Expand-only. Down drops only that column; every row keeps
/// its other values.
/// </summary>
public partial class AddPipelineSchedulerLastRun : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "last_run_started_at",
            table: "pipeline_scheduler",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "last_run_started_at",
            table: "pipeline_scheduler");
    }
}
