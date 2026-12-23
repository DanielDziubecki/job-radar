using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the nullable raw_offers.not_fully_read_since (timestamptz): when a Board offer was stored with its listing
/// content only because its own page wasn't read yet (#271). Expand-only: every existing row reads back null. Down
/// drops only that column; payloads and hashes stay.
/// </summary>
public partial class AddRawOfferNotFullyRead : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "not_fully_read_since",
            table: "raw_offers",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "not_fully_read_since",
            table: "raw_offers");
    }
}
