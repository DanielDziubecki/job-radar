using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates pipeline_scheduler, the daily pipeline's scheduler state: one row (id = 1, a CHECK) with the paused flag and
/// its update time, seeded as (1, false). Expand-only. Down drops only that table (the scheduler is then never paused);
/// every other table keeps its rows.
/// </summary>
public partial class AddPipelineScheduler : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "pipeline_scheduler",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                paused = table.Column<bool>(type: "boolean", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_pipeline_scheduler", x => x.id);
                table.CheckConstraint("CK_pipeline_scheduler_single_row", "id = 1");
            });

        migrationBuilder.Sql("INSERT INTO pipeline_scheduler (id, paused, updated_at) VALUES (1, false, now());");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "pipeline_scheduler");
    }
}
