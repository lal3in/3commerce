using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Payments.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DisputeReferenceUnique : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ADR-0094: a payment's dispute reversal ({payment}:chargeback) and its reinstatement ({…}:chargeback-reinstate)
            // become unique. A ledger written before this fix may already hold a second copy of one (two dispute webhooks
            // that raced, audit money F1), and the index could not be built over it. Such a copy keeps every amount — it is
            // a real posting, corrected only by a reversing entry — but its reference gets the suffix "#dup-{its id}", so
            // the index builds, a later reinstatement reverses exactly the first copy (it reads the reference with
            // SingleOrDefault), and an operator can find the copy to correct it. The NOTICE names how many there were.
            // JournalEntries is append-only (trg_entries_append_only blocks UPDATE): disabled for this one statement only,
            // as LedgerLineCurrency did for its backfill. A no-op on a ledger without duplicates.
            migrationBuilder.Sql(@"
                ALTER TABLE payments.""JournalEntries"" DISABLE TRIGGER trg_entries_append_only;
                WITH ranked AS (
                    SELECT ""Id"", row_number() OVER (PARTITION BY ""Reference"" ORDER BY ""CreatedAt"", ""Id"") AS n
                    FROM payments.""JournalEntries""
                    WHERE ""Reference"" LIKE '%:chargeback' OR ""Reference"" LIKE '%:chargeback-reinstate'),
                moved AS (
                    UPDATE payments.""JournalEntries"" e SET ""Reference"" = e.""Reference"" || '#dup-' || e.""Id""
                    FROM ranked r WHERE r.""Id"" = e.""Id"" AND r.n > 1
                    RETURNING e.""Id"")
                SELECT count(*) FROM moved;
                ALTER TABLE payments.""JournalEntries"" ENABLE TRIGGER trg_entries_append_only;
                DO $$
                DECLARE copies bigint;
                BEGIN
                    SELECT count(*) INTO copies FROM payments.""JournalEntries"" WHERE ""Reference"" LIKE '%:chargeback#dup-%' OR ""Reference"" LIKE '%:chargeback-reinstate#dup-%';
                    IF copies > 0 THEN
                        RAISE WARNING 'ADR-0094: % duplicate dispute journal entr(y/ies) re-referenced ""…#dup-{id}"" — each over-reverses its payment; post a reversing entry', copies;
                    END IF;
                END $$;");

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntries_DisputeReference",
                schema: "payments",
                table: "JournalEntries",
                column: "Reference",
                unique: true,
                filter: "\"Reference\" LIKE '%:chargeback' OR \"Reference\" LIKE '%:chargeback-reinstate'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_JournalEntries_DisputeReference",
                schema: "payments",
                table: "JournalEntries");
        }
    }
}
