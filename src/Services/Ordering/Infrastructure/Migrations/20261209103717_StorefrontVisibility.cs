using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class StorefrontVisibility : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AccessVersion",
                schema: "ordering",
                table: "StorefrontTaxCopies",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfigAsOf",
                schema: "ordering",
                table: "StorefrontTaxCopies",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPreview",
                schema: "ordering",
                table: "StorefrontTaxCopies",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Visibility",
                schema: "ordering",
                table: "StorefrontTaxCopies",
                type: "integer",
                nullable: false,
                // ADR-0083: a copy projected before visibility existed is Private (fail closed) until Catalog re-publishes
                // its config (POST /api/catalog/admin/products/republish-facts also re-sends every storefront config).
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AccessVersion",
                schema: "ordering",
                table: "StorefrontTaxCopies");

            migrationBuilder.DropColumn(
                name: "ConfigAsOf",
                schema: "ordering",
                table: "StorefrontTaxCopies");

            migrationBuilder.DropColumn(
                name: "IsPreview",
                schema: "ordering",
                table: "StorefrontTaxCopies");

            migrationBuilder.DropColumn(
                name: "Visibility",
                schema: "ordering",
                table: "StorefrontTaxCopies");
        }
    }
}
