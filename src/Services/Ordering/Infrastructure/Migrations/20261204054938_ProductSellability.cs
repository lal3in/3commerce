using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations;

/// <inheritdoc />
public partial class ProductSellability : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ProductPublicationCopies",
            schema: "ordering",
            columns: table => new
            {
                ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                StorefrontId = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                Published = table.Column<bool>(type: "boolean", nullable: false),
                AsOf = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProductPublicationCopies", x => new { x.ProductId, x.StorefrontId });
            });

        migrationBuilder.CreateTable(
            name: "ProductStatusCopies",
            schema: "ordering",
            columns: table => new
            {
                ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                AsOf = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProductStatusCopies", x => x.ProductId);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ProductPublicationCopies",
            schema: "ordering");

        migrationBuilder.DropTable(
            name: "ProductStatusCopies",
            schema: "ordering");
    }
}
