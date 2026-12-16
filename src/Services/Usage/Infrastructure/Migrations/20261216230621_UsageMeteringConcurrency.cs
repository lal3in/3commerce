using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Usage.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UsageMeteringConcurrency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UsageRecords_TenantId_ReferenceId",
                schema: "usage",
                table: "UsageRecords");

            // ADR-0095: a usage reference counts once per tenant. Records written before this fix may hold duplicates (a retry
            // that raced its original — audit messaging F5), and the unique index could not be built over them. First, a blank
            // reference is no reference: the service never matched one (IsNullOrWhiteSpace), so it becomes NULL. Then every
            // later copy of a reference (by OccurredAt, Id) gets the suffix "#dup-{its id}". Quantities are untouched: such a
            // copy was counted into its balance, and a balance whose period was billed since can only be corrected by an
            // operator (credit or adjust) — the WARNING says how many there were. A no-op without duplicates.
            migrationBuilder.Sql(@"
                DO $$
                DECLARE blanks bigint; copies bigint;
                BEGIN
                    UPDATE usage.""UsageRecords"" SET ""ReferenceId"" = NULL WHERE btrim(""ReferenceId"") = '';
                    GET DIAGNOSTICS blanks = ROW_COUNT;
                    WITH ranked AS (
                        SELECT ""Id"", row_number() OVER (PARTITION BY ""TenantId"", ""ReferenceId"" ORDER BY ""OccurredAt"", ""Id"") AS n
                        FROM usage.""UsageRecords""
                        WHERE ""ReferenceId"" IS NOT NULL)
                    UPDATE usage.""UsageRecords"" r SET ""ReferenceId"" = r.""ReferenceId"" || '#dup-' || r.""Id""
                    FROM ranked d WHERE d.""Id"" = r.""Id"" AND d.n > 1;
                    GET DIAGNOSTICS copies = ROW_COUNT;
                    IF blanks > 0 THEN
                        RAISE NOTICE 'ADR-0095: % usage record(s) with a blank reference now have none', blanks;
                    END IF;
                    IF copies > 0 THEN
                        RAISE WARNING 'ADR-0095: % duplicate usage record(s) re-referenced ""…#dup-{id}"" — each was counted twice into its balance; review and credit the customer', copies;
                    END IF;
                END $$;");

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                schema: "usage",
                table: "UsageBalances",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_TenantId_ReferenceId",
                schema: "usage",
                table: "UsageRecords",
                columns: new[] { "TenantId", "ReferenceId" },
                unique: true,
                filter: "\"ReferenceId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UsageRecords_TenantId_ReferenceId",
                schema: "usage",
                table: "UsageRecords");

            migrationBuilder.DropColumn(
                name: "xmin",
                schema: "usage",
                table: "UsageBalances");

            migrationBuilder.CreateIndex(
                name: "IX_UsageRecords_TenantId_ReferenceId",
                schema: "usage",
                table: "UsageRecords",
                columns: new[] { "TenantId", "ReferenceId" });
        }
    }
}
