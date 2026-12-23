namespace ThreeCommerce.Payments.Domain.Ledger;

/// <summary>
/// Payments' local read copy of a storefront's OPERATOR-CONFIGURABLE ledger account codes (phase 2,
/// ADR-0008 projection), fed by Catalog's <c>StorefrontConfigChanged</c>: revenue, tax, receivable and
/// shipping income — the income side a store can rename. A sale/refund attributed to a storefront posts
/// its revenue and tax to these accounts (the receivable bridges cash settlement); Catalog stays the
/// owner and editor of the codes. The rest of the storefront's chart (cash/fees per PSP, refunds-contra,
/// COGS, write-offs, supplier/carrier payables) is DERIVED deterministically from the storefront id
/// (Accounts.*StoreFor), not stored here. Per the ledger_sf mandate every attributed movement posts to
/// the store's own accounts — there is no shared/platform-default account (ADR-0044); the shared
/// constants remain only as the forward-only fallback for genuinely unattributed (null-storefront)
/// postings, which the NoSharedAccountPostingTests guard proves attributed paths never hit.
/// </summary>
public sealed class StorefrontLedgerAccounts
{
    public Guid StorefrontId { get; set; }

    /// <summary>
    /// The tenant that owns the storefront, projected from the same event (audit D1, ADR-0091). The admin ledger reads
    /// attribute a store's postings (its <c>store-{id}</c> account codes) to this tenant. Null on a projection written
    /// before the column that no payment account could attribute (migration <c>PaymentTenantBinding</c>).
    /// </summary>
    public Guid? TenantId { get; set; }
    public required string ReceivableAccountCode { get; set; }
    public required string RevenueAccountCode { get; set; }
    public required string TaxAccountCode { get; set; }
    /// <summary>Shipping-income account for the store; null on pre-shipping-split projections.</summary>
    public string? ShippingAccountCode { get; set; }

    /// <summary>
    /// The storefront's tax rate in basis points (1000 = 10%), projected from the same event (ADR-0063 P4) so a
    /// renewal / usage charge resolves the rate IN FORCE at the charge, like checkout does at the sale. Null on
    /// a projection written before this column — tax is then unknown and not posted (never guessed).
    /// </summary>
    public int? TaxRateBasisPoints { get; set; }

    /// <summary>ADR-0038: the store's shelf prices CONTAIN the tax (AU GST / EU VAT) rather than having it added.</summary>
    public bool TaxInclusive { get; set; }

    /// <summary>
    /// Where the storefront's sales are taxed (ADR-0063 P2: ISO country + optional subdivision, <c>DE</c>, <c>DE-BY</c>),
    /// projected from the same event — the seller's HOME Member State when it is an EU one, which a renewal needs to tell
    /// a cross-border supply from a domestic one when it re-decides the OSS scheme (ADR-0063 § 16, OSS threshold
    /// crossing). <c>""</c> = not configured (or projected before this column): no re-decision, the renewal keeps the
    /// scheme it was sold under.
    /// </summary>
    public string TaxJurisdiction { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// The <c>AsOf</c> of the storefront config this row last applied (ADR-0100): an older snapshot (an overtaken or
    /// retried message) is dropped, so an old tax rate or account code never comes back. Null = none carried one yet.
    /// </summary>
    public DateTimeOffset? ConfigAsOf { get; set; }
}
