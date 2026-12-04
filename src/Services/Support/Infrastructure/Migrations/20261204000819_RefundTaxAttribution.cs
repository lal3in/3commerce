using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Support.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RefundTaxAttribution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TaxInclusive",
                schema: "support",
                table: "RmaRequestLines",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TaxMinor",
                schema: "support",
                table: "RmaRequestLines",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TaxInclusive",
                schema: "support",
                table: "OrderSnapshots",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TaxMinor",
                schema: "support",
                table: "OrderSnapshotLines",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TaxInclusive",
                schema: "support",
                table: "RmaRequestLines");

            migrationBuilder.DropColumn(
                name: "TaxMinor",
                schema: "support",
                table: "RmaRequestLines");

            migrationBuilder.DropColumn(
                name: "TaxInclusive",
                schema: "support",
                table: "OrderSnapshots");

            migrationBuilder.DropColumn(
                name: "TaxMinor",
                schema: "support",
                table: "OrderSnapshotLines");
        }
    }
}
