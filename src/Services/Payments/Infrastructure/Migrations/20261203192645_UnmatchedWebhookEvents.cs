using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Payments.Infrastructure.Migrations;

/// <inheritdoc />
public partial class UnmatchedWebhookEvents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UnmatchedWebhookEvents",
            schema: "payments",
            columns: table => new
            {
                EventId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                PaymentIntentId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                FirstSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UnmatchedWebhookEvents", x => x.EventId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UnmatchedWebhookEvents_LastSeenAt",
            schema: "payments",
            table: "UnmatchedWebhookEvents",
            column: "LastSeenAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "UnmatchedWebhookEvents",
            schema: "payments");
    }
}
