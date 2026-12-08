using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations;

/// <inheritdoc />
public partial class ShippingUnitDimensions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ShipHeightMm",
            schema: "ordering",
            table: "ProductVariantCopies",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ShipLengthMm",
            schema: "ordering",
            table: "ProductVariantCopies",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ShipWeightGrams",
            schema: "ordering",
            table: "ProductVariantCopies",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ShipWidthMm",
            schema: "ordering",
            table: "ProductVariantCopies",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ShipHeightMm",
            schema: "ordering",
            table: "ProductVariantCopies");

        migrationBuilder.DropColumn(
            name: "ShipLengthMm",
            schema: "ordering",
            table: "ProductVariantCopies");

        migrationBuilder.DropColumn(
            name: "ShipWeightGrams",
            schema: "ordering",
            table: "ProductVariantCopies");

        migrationBuilder.DropColumn(
            name: "ShipWidthMm",
            schema: "ordering",
            table: "ProductVariantCopies");
    }
}
