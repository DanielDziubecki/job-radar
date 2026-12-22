using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Creates cv_tailoring_attempts (#298): one row per committed paid tailoring attempt with its reservation time, which
/// the monthly allowance counts instead of cv_versions.queued_at. No foreign key, so a deleted offer's attempts stay
/// counted. Backfills one row per attempt already committed (1..attempts of every cv_versions row), dated at the
/// migration time because cv_versions stores no attempt time: those attempts count for the next 31 days. Expand-only;
/// cv_versions is not changed. Down drops only the table.
/// </summary>
public partial class AddCvTailoringAttempts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "cv_tailoring_attempts",
            columns: table => new
            {
                offer_id = table.Column<long>(type: "bigint", nullable: false),
                upload_id = table.Column<Guid>(type: "uuid", nullable: false),
                attempt = table.Column<int>(type: "integer", nullable: false),
                reserved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cv_tailoring_attempts", x => new { x.offer_id, x.upload_id, x.attempt });
                table.CheckConstraint("CK_cv_tailoring_attempts_attempt", "attempt BETWEEN 1 AND 3");
            });

        migrationBuilder.CreateIndex(
            name: "IX_cv_tailoring_attempts_reserved_at",
            table: "cv_tailoring_attempts",
            column: "reserved_at");

        migrationBuilder.Sql(
            """
            INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at)
            SELECT v.offer_id, v.upload_id, n.attempt, now()
            FROM cv_versions v
            CROSS JOIN LATERAL generate_series(1, LEAST(v.attempts, 3)) AS n(attempt)
            WHERE v.attempts > 0;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cv_tailoring_attempts");
    }
}
