using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations;

/// <inheritdoc />
public partial class DurableCheckoutTimeout : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // ADR-0073. The DB default is a real deadline, not 0001-01-01: during a rollout a replica still running the
        // previous build inserts sagas without this column, and a year-1 default would make the sweep cancel those
        // brand-new checkouts at once. (Migration-only on purpose — the model always sets ExpiresAt itself.)
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ExpiresAt",
            schema: "ordering",
            table: "CheckoutStates",
            type: "timestamp with time zone",
            nullable: false,
            defaultValueSql: "now() + interval '30 minutes'");

        // Sagas in flight at deploy time had only an in-memory timeout, which this very deploy loses: give them
        // their deadline so the sweep cancels the ones that are already overdue.
        migrationBuilder.Sql("""UPDATE ordering."CheckoutStates" SET "ExpiresAt" = "CreatedAt" + interval '30 minutes';""");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ExpirySweptAt",
            schema: "ordering",
            table: "CheckoutStates",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "JobRuns",
            schema: "ordering",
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
            schema: "ordering",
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

        migrationBuilder.CreateIndex(
            name: "IX_CheckoutStates_CurrentState_ExpiresAt",
            schema: "ordering",
            table: "CheckoutStates",
            columns: new[] { "CurrentState", "ExpiresAt" });

        migrationBuilder.CreateIndex(
            name: "IX_CheckoutAttempts_Status_CreatedAt",
            schema: "ordering",
            table: "CheckoutAttempts",
            columns: new[] { "Status", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_JobRuns_JobName_StartedAt",
            schema: "ordering",
            table: "JobRuns",
            columns: new[] { "JobName", "StartedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "JobRuns",
            schema: "ordering");

        migrationBuilder.DropTable(
            name: "ScheduleOverrides",
            schema: "ordering");

        migrationBuilder.DropIndex(
            name: "IX_CheckoutStates_CurrentState_ExpiresAt",
            schema: "ordering",
            table: "CheckoutStates");

        migrationBuilder.DropIndex(
            name: "IX_CheckoutAttempts_Status_CreatedAt",
            schema: "ordering",
            table: "CheckoutAttempts");

        migrationBuilder.DropColumn(
            name: "ExpiresAt",
            schema: "ordering",
            table: "CheckoutStates");

        migrationBuilder.DropColumn(
            name: "ExpirySweptAt",
            schema: "ordering",
            table: "CheckoutStates");
    }
}
