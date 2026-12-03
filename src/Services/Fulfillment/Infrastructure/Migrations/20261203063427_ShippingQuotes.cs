using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Fulfillment.Infrastructure.Migrations;

/// <inheritdoc />
public partial class ShippingQuotes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ShippingQuotes",
            schema: "fulfillment",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                StorefrontId = table.Column<Guid>(type: "uuid", nullable: true),
                Carrier = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                Service = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ServiceName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                AmountMinor = table.Column<long>(type: "bigint", nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                EstimatedDays = table.Column<int>(type: "integer", nullable: false),
                DestinationCountry = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                DestinationPostcode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ShippingQuotes", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ShippingQuotes_ExpiresAt",
            schema: "fulfillment",
            table: "ShippingQuotes",
            column: "ExpiresAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ShippingQuotes",
            schema: "fulfillment");
    }
}
