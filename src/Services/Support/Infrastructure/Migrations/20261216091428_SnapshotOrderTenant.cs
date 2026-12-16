using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Support.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SnapshotOrderTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                schema: "support",
                table: "OrderSnapshots",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrderSnapshots_TenantId",
                schema: "support",
                table: "OrderSnapshots",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OrderSnapshots_TenantId",
                schema: "support",
                table: "OrderSnapshots");

            migrationBuilder.DropColumn(
                name: "TenantId",
                schema: "support",
                table: "OrderSnapshots");
        }
    }
}
