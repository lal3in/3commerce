using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Payments.Domain.Ledger;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Which part of the ledger a tenant's operator may read (audit D1, ADR-0091). Journal entries carry no tenant: a posting
/// belongs to a storefront through the <c>store-{id:N}</c> token in its account codes (<c>revenue.store-…</c>,
/// <c>cash.store-….stripe</c> — the same attribution the admin's storefront filter uses), and a storefront belongs to the
/// tenant Payments learned from Catalog's <c>StorefrontConfigChanged</c> (<see cref="StorefrontLedgerAccounts.TenantId"/>) or
/// from a <see cref="Domain.PaymentAccount"/> of the store.
/// <list type="bullet">
/// <item><b>Any tenant but the host default:</b> only postings to ITS stores' accounts — an entry with at least one such
/// line, a balance of such an account. A tenant with no store sees nothing.</item>
/// <item><b>The host default tenant</b> (the platform's own, single-tenant-era tenant): everything except other tenants'
/// stores — it owns the shared accounts every pre-storefront posting used (<c>revenue.sales</c>, <c>cash.stripe</c>) and any
/// store whose tenant Payments has not learned yet. With one tenant this is the whole ledger, as before.</item>
/// </list>
/// </summary>
public sealed record LedgerTenantView(Guid TenantId, bool IsHostDefault, string[] OwnPatterns, string[] ForeignPatterns)
{
    /// <summary>The token a storefront's account codes carry (<c>store-{id:N}</c>).</summary>
    public static string StoreToken(Guid storefrontId) => $"store-{storefrontId:N}";

    /// <summary>Builds the view of <paramref name="tenantId"/> from Payments' own storefront → tenant knowledge.</summary>
    public static async Task<LedgerTenantView> ForAsync(PaymentsDbContext db, Guid tenantId, Guid hostDefaultTenantId, CancellationToken ct)
    {
        var projected = await db.StorefrontLedgerAccounts.AsNoTracking()
            .Where(s => s.TenantId != null)
            .Select(s => new { s.StorefrontId, TenantId = s.TenantId!.Value })
            .ToListAsync(ct);
        var accounts = await db.PaymentAccounts.AsNoTracking()
            .Select(a => new { a.StorefrontId, a.TenantId })
            .Distinct()
            .ToListAsync(ct);
        var owners = projected.Concat(accounts)
            .GroupBy(x => x.StorefrontId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TenantId).ToHashSet());

        var own = owners.Where(o => o.Value.Contains(tenantId)).Select(o => Pattern(o.Key)).ToArray();
        var foreign = owners.Where(o => !o.Value.Contains(tenantId)).Select(o => Pattern(o.Key)).ToArray();
        return new LedgerTenantView(tenantId, tenantId == hostDefaultTenantId, own, foreign);
    }

    /// <summary>Whether a storefront's books are in this view.</summary>
    public bool Covers(Guid storefrontId)
    {
        var pattern = Pattern(storefrontId);
        return IsHostDefault ? !ForeignPatterns.Contains(pattern) : OwnPatterns.Contains(pattern);
    }

    /// <summary>The entries this tenant may read.</summary>
    public IQueryable<JournalEntry> Entries(IQueryable<JournalEntry> entries)
    {
        if (IsHostDefault)
        {
            if (ForeignPatterns.Length == 0)
            {
                return entries;
            }

            var foreign = ForeignPatterns;
            return entries.Where(e => !e.Lines.Any(l => foreign.Any(p => EF.Functions.Like(l.AccountCode, p))));
        }

        var own = OwnPatterns;
        return entries.Where(e => e.Lines.Any(l => own.Any(p => EF.Functions.Like(l.AccountCode, p))));
    }

    /// <summary>The journal lines (for balances) this tenant may read.</summary>
    public IQueryable<JournalLine> Lines(IQueryable<JournalLine> lines)
    {
        if (IsHostDefault)
        {
            if (ForeignPatterns.Length == 0)
            {
                return lines;
            }

            var foreign = ForeignPatterns;
            return lines.Where(l => !foreign.Any(p => EF.Functions.Like(l.AccountCode, p)));
        }

        var own = OwnPatterns;
        return lines.Where(l => own.Any(p => EF.Functions.Like(l.AccountCode, p)));
    }

    /// <summary>The chart-of-accounts rows this tenant may read.</summary>
    public IQueryable<LedgerAccount> Accounts(IQueryable<LedgerAccount> accounts)
    {
        if (IsHostDefault)
        {
            if (ForeignPatterns.Length == 0)
            {
                return accounts;
            }

            var foreign = ForeignPatterns;
            return accounts.Where(a => !foreign.Any(p => EF.Functions.Like(a.Code, p)));
        }

        var own = OwnPatterns;
        return accounts.Where(a => own.Any(p => EF.Functions.Like(a.Code, p)));
    }

    private static string Pattern(Guid storefrontId) => $"%{StoreToken(storefrontId)}%";
}
