using System;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobRadar.Core.Storage.Migrations;

/// <summary>
/// Adds the run progress of a managed source to offer_sources (#368): run_stage, run_started_at, progress_updated_at,
/// pages_scanned, pages_total, offers_scanned and offers_saved. All nullable without a default, so existing rows read
/// null. Expand-only. Down drops only these columns.
/// </summary>
public partial class AddSourceRunProgress : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "run_stage",
            table: "offer_sources",
            type: "character varying(20)",
            maxLength: 20,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "run_started_at",
            table: "offer_sources",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "progress_updated_at",
            table: "offer_sources",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "pages_scanned",
            table: "offer_sources",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "pages_total",
            table: "offer_sources",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "offers_scanned",
            table: "offer_sources",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "offers_saved",
            table: "offer_sources",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "offers_saved",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "offers_scanned",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "pages_total",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "pages_scanned",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "progress_updated_at",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "run_started_at",
            table: "offer_sources");

        migrationBuilder.DropColumn(
            name: "run_stage",
            table: "offer_sources");
    }
}
