using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OrderListIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Orders_TenantId_CreatedAt",
                schema: "ordering",
                table: "Orders",
                columns: new[] { "TenantId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_UserId_CreatedAt",
                schema: "ordering",
                table: "Orders",
                columns: new[] { "UserId", "CreatedAt", "Id" },
                descending: new[] { false, true, true });

            // Guest-order attach (GuestOrderAttachConsumer): lower(Email) over orders nobody owns yet. EF cannot
            // model an expression index, so it is raw SQL (schema-qualified, ADR-0022); the snapshot ignores it.
            migrationBuilder.Sql(
                "CREATE INDEX \"IX_Orders_GuestEmailLower\" ON ordering.\"Orders\" (lower(\"Email\")) WHERE \"UserId\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ordering.\"IX_Orders_GuestEmailLower\";");

            migrationBuilder.DropIndex(
                name: "IX_Orders_TenantId_CreatedAt",
                schema: "ordering",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_UserId_CreatedAt",
                schema: "ordering",
                table: "Orders");
        }
    }
}
