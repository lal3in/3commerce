using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations;

/// <inheritdoc />
public partial class ReadModelVersions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "ordering",
            table: "SupplierWarehouseCopies",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "ordering",
            table: "SupplierApprovalCopies",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "ordering",
            table: "PromotionCopies",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "ordering",
            table: "ProductTypeShippingPolicyCopies",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "ordering",
            table: "ProductCopies",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "ordering",
            table: "OfferCopies",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "ordering",
            table: "SupplierWarehouseCopies");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "ordering",
            table: "SupplierApprovalCopies");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "ordering",
            table: "PromotionCopies");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "ordering",
            table: "ProductTypeShippingPolicyCopies");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "ordering",
            table: "ProductCopies");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "ordering",
            table: "OfferCopies");
    }
}
