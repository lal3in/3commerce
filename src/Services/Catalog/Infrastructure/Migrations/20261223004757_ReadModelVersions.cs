using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Catalog.Infrastructure.Migrations;

/// <inheritdoc />
public partial class ReadModelVersions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "StockVersion",
            schema: "catalog",
            table: "Variants",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "catalog",
            table: "SupportedCurrencies",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AsOf",
            schema: "catalog",
            table: "SupplierApprovalCopies",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "StockVersion",
            schema: "catalog",
            table: "Variants");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "catalog",
            table: "SupportedCurrencies");

        migrationBuilder.DropColumn(
            name: "AsOf",
            schema: "catalog",
            table: "SupplierApprovalCopies");
    }
}
