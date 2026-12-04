using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// What a payment's earlier refunds already took back from its tax and shipping-income accounts (ADR-0077, audit money
/// F3), read from the booked refund entries themselves — each referenced by its refund id, like
/// <see cref="OssTaxReversals"/> — so the reversal that completes the payment can take the exact remainder, whatever each
/// earlier refund rounded to or was attributed to.
/// </summary>
public static class PaymentReversals
{
    public static async Task<ReversalSplit.Reversed> BeforeAsync(
        PaymentsDbContext db, Payment payment, StorefrontLedgerAccounts? accounts, CancellationToken ct)
    {
        var refundReferences = await db.Refunds.AsNoTracking()
            .Where(r => r.PaymentIntentId == payment.PaymentIntentId)
            .Select(r => r.Id.ToString())
            .ToListAsync(ct);
        if (refundReferences.Count == 0)
        {
            return ReversalSplit.Reversed.Nothing;
        }

        var entries = await db.JournalEntries.AsNoTracking()
            .Include(e => e.Lines)
            .Where(e => refundReferences.Contains(e.Reference))
            .ToListAsync(ct);

        // The accounts Ledger.Refund debits: the store's own tax account (and its OSS sub-accounts) or the shared one;
        // the store's shipping-income account or the shared one.
        var taxAccount = accounts?.TaxAccountCode;
        var shippingAccount = string.IsNullOrWhiteSpace(accounts?.ShippingAccountCode) ? Accounts.ShippingIncome : accounts.ShippingAccountCode;
        var tax = entries.Sum(e => -Ledger.TaxOf(e, taxAccount));
        var shipping = entries.SelectMany(e => e.Lines)
            .Where(l => l.AccountCode == shippingAccount)
            .Sum(l => l.DebitMinor - l.CreditMinor);
        return new ReversalSplit.Reversed(Math.Max(0, tax), Math.Max(0, shipping));
    }
}
