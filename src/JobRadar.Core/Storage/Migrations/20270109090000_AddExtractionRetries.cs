using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds offer_extractions.empty_answer_retries (#423): how many times an offer's current content was extracted again after
/// an answer_empty or answer_truncated failure. Integer, not null, default 0, so existing rows read 0. Expand-only. Down
/// drops only this column.
/// </summary>
public partial class AddExtractionRetries : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "empty_answer_retries",
            table: "offer_extractions",
            type: "integer",
            nullable: false,
            defaultValue: 0);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "empty_answer_retries",
            table: "offer_extractions");
    }
}
