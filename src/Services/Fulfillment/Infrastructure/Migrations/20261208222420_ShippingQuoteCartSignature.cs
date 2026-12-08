using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Fulfillment.Infrastructure.Migrations;

/// <inheritdoc />
public partial class ShippingQuoteCartSignature : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CartSignature",
            schema: "fulfillment",
            table: "ShippingQuotes",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ParcelWeightGrams",
            schema: "fulfillment",
            table: "ShippingQuotes",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CartSignature",
            schema: "fulfillment",
            table: "ShippingQuotes");

        migrationBuilder.DropColumn(
            name: "ParcelWeightGrams",
            schema: "fulfillment",
            table: "ShippingQuotes");
    }
}
