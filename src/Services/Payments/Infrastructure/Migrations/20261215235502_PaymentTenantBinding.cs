using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Payments.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PaymentTenantBinding : Migration
    {
        /// <summary>The seeded default tenant: the owner of whatever no other row attributes.</summary>
        public const string SeededDefaultTenant = "00000000-0000-0000-0000-000000000001";

        /// <summary>
        /// Attributes the rows that predate the tenant columns (they hold the all-zero tenant), in order:
        /// <list type="number">
        /// <item>a renewal payment → its subscription's tenant;</item>
        /// <item>a usage-charge payment → its usage charge's tenant (by the charge reference);</item>
        /// <item>a subscription order's checkout payment → that subscription's tenant;</item>
        /// <item>a storefront payment → the tenant of the storefront's payment account;</item>
        /// <item>anything else → the seeded default tenant;</item>
        /// <item>a refund → its payment's tenant (by intent, else the order's checkout payment), else the seeded default;</item>
        /// <item>a storefront ledger projection → its payment account's tenant, else left NULL (the next
        /// <c>StorefrontConfigChanged</c> carries the tenant; until then the store reads as the host default tenant's).</item>
        /// </list>
        /// </summary>
        public const string BackfillSql = $"""
            UPDATE payments."Payments" p SET "TenantId" = s."TenantId"
            FROM payments."Subscriptions" s
            WHERE p."TenantId" = '00000000-0000-0000-0000-000000000000' AND p."SubscriptionId" = s."Id";

            UPDATE payments."Payments" p SET "TenantId" = u."TenantId"
            FROM payments."UsageCharges" u
            WHERE p."TenantId" = '00000000-0000-0000-0000-000000000000' AND p."ChargeReference" = u."Reference";

            UPDATE payments."Payments" p SET "TenantId" = s."TenantId"
            FROM (SELECT DISTINCT ON ("OrderId") "OrderId", "TenantId" FROM payments."Subscriptions" ORDER BY "OrderId", "CreatedAt") s
            WHERE p."TenantId" = '00000000-0000-0000-0000-000000000000'
              AND p."OrderId" <> '00000000-0000-0000-0000-000000000000' AND p."OrderId" = s."OrderId";

            UPDATE payments."Payments" p SET "TenantId" = a."TenantId"
            FROM (SELECT DISTINCT ON ("StorefrontId") "StorefrontId", "TenantId" FROM payments."PaymentAccounts" ORDER BY "StorefrontId", "CreatedAt") a
            WHERE p."TenantId" = '00000000-0000-0000-0000-000000000000' AND p."StorefrontId" = a."StorefrontId";

            UPDATE payments."Payments" SET "TenantId" = '{SeededDefaultTenant}'
            WHERE "TenantId" = '00000000-0000-0000-0000-000000000000';

            UPDATE payments."Refunds" r SET "TenantId" = p."TenantId"
            FROM payments."Payments" p
            WHERE r."TenantId" = '00000000-0000-0000-0000-000000000000' AND p."PaymentIntentId" <> '' AND r."PaymentIntentId" = p."PaymentIntentId";

            UPDATE payments."Refunds" r SET "TenantId" = p."TenantId"
            FROM payments."Payments" p
            WHERE r."TenantId" = '00000000-0000-0000-0000-000000000000' AND p."Kind" = 1 AND r."OrderId" = p."OrderId";

            UPDATE payments."Refunds" SET "TenantId" = '{SeededDefaultTenant}'
            WHERE "TenantId" = '00000000-0000-0000-0000-000000000000';

            UPDATE payments."StorefrontLedgerAccounts" s SET "TenantId" = a."TenantId"
            FROM (SELECT DISTINCT ON ("StorefrontId") "StorefrontId", "TenantId" FROM payments."PaymentAccounts" ORDER BY "StorefrontId", "CreatedAt") a
            WHERE s."TenantId" IS NULL AND s."StorefrontId" = a."StorefrontId";
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CreatedBy",
                schema: "payments",
                table: "SupplierBankAccounts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastEditedBy",
                schema: "payments",
                table: "SupplierBankAccounts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                schema: "payments",
                table: "StorefrontLedgerAccounts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                schema: "payments",
                table: "Refunds",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                schema: "payments",
                table: "Payments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            // Backfill (audit D1, ADR-0091): every existing payment, refund and storefront projection gets the tenant the data in
            // this database can prove, most specific first; what nothing proves is the seeded default tenant (the platform's
            // single-tenant-era tenant — Tenancy:DefaultTenantId cannot be read from a migration).
            migrationBuilder.Sql(BackfillSql);

            // The zero default only existed to add the NOT NULL columns; every writer sets the tenant from now on.
            migrationBuilder.Sql("""
                ALTER TABLE payments."Payments" ALTER COLUMN "TenantId" DROP DEFAULT;
                ALTER TABLE payments."Refunds" ALTER COLUMN "TenantId" DROP DEFAULT;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_StorefrontLedgerAccounts_TenantId",
                schema: "payments",
                table: "StorefrontLedgerAccounts",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_Refunds_TenantId",
                schema: "payments",
                table: "Refunds",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_Payments_TenantId_StorefrontId",
                schema: "payments",
                table: "Payments",
                columns: new[] { "TenantId", "StorefrontId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StorefrontLedgerAccounts_TenantId",
                schema: "payments",
                table: "StorefrontLedgerAccounts");

            migrationBuilder.DropIndex(
                name: "IX_Refunds_TenantId",
                schema: "payments",
                table: "Refunds");

            migrationBuilder.DropIndex(
                name: "IX_Payments_TenantId_StorefrontId",
                schema: "payments",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "CreatedBy",
                schema: "payments",
                table: "SupplierBankAccounts");

            migrationBuilder.DropColumn(
                name: "LastEditedBy",
                schema: "payments",
                table: "SupplierBankAccounts");

            migrationBuilder.DropColumn(
                name: "TenantId",
                schema: "payments",
                table: "StorefrontLedgerAccounts");

            migrationBuilder.DropColumn(
                name: "TenantId",
                schema: "payments",
                table: "Refunds");

            migrationBuilder.DropColumn(
                name: "TenantId",
                schema: "payments",
                table: "Payments");
        }
    }
}
