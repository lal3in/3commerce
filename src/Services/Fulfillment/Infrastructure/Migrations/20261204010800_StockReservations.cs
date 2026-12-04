using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Fulfillment.Infrastructure.Migrations;

/// <inheritdoc />
public partial class StockReservations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "JobRuns",
            schema: "fulfillment",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                JobName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_JobRuns", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ScheduleOverrides",
            schema: "fulfillment",
            columns: table => new
            {
                JobName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Cron = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Paused = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScheduleOverrides", x => x.JobName);
            });

        migrationBuilder.CreateTable(
            name: "StockReservations",
            schema: "fulfillment",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                EndReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_StockReservations", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_JobRuns_JobName_StartedAt",
            schema: "fulfillment",
            table: "JobRuns",
            columns: new[] { "JobName", "StartedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_StockReservations_OrderId",
            schema: "fulfillment",
            table: "StockReservations",
            column: "OrderId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_StockReservations_Status_ExpiresAt",
            schema: "fulfillment",
            table: "StockReservations",
            columns: new[] { "Status", "ExpiresAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "JobRuns",
            schema: "fulfillment");

        migrationBuilder.DropTable(
            name: "ScheduleOverrides",
            schema: "fulfillment");

        migrationBuilder.DropTable(
            name: "StockReservations",
            schema: "fulfillment");
    }
}
