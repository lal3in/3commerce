using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.Payments.Api.Endpoints;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdmin(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin").WithTags("Admin").RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/ledger/accounts", ListAccounts);
        group.MapGet("/ledger/entries", ListEntries);
        group.MapGet("/ledger/balances", ListBalances);
        group.MapGet("/ledger/storefronts/{storefrontId:guid}/chart", StorefrontChart);
        group.MapPost("/refunds", RequestRefund)
            .WithSummary("Refund an order's payment, or a renewal / usage charge by chargeReference. Requires the payment.refund permission (403 without it) and a fresh MFA step-up (403 step_up_required, ADR-0085).")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }

    /// <summary>
    /// A storefront's full per-storefront chart of accounts (ledger_sf_4): every account role a movement
    /// for this store posts to, resolved to the store's own code — income codes from the projected
    /// <see cref="Ledger.StorefrontLedgerAccounts"/> (operator-configurable, ADR-0008) and the deterministic
    /// cost/settlement codes derived from the storefront id (Accounts.*StoreFor, one cash/fee/chargeback-fee
    /// triple per known PSP). This is the authoritative derivation; the admin overlays posted balances on it.
    /// No shared/default account appears — the whole point of the invariant.
    /// </summary>
    private static async Task<Ok<List<ChartAccountDto>>> StorefrontChart(Guid storefrontId, PaymentsDbContext db, CancellationToken ct)
    {
        var projection = await db.StorefrontLedgerAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.StorefrontId == storefrontId, ct);

        var sid = storefrontId;
        var rows = new List<ChartAccountDto>
        {
            new("Revenue", projection?.RevenueAccountCode ?? $"revenue.store-{sid:N}", "Sales revenue", nameof(AccountType.Revenue)),
            new("Refunds", Accounts.RefundsStoreFor(sid), "Refunds (contra-revenue)", nameof(AccountType.Revenue)),
            new("Shipping income", projection?.ShippingAccountCode ?? $"shipping.store-{sid:N}", "Shipping income", nameof(AccountType.Revenue)),
            new("Tax collected", projection?.TaxAccountCode ?? $"tax.store-{sid:N}", "Tax collected", nameof(AccountType.Liability)),
            new("Receivable", projection?.ReceivableAccountCode ?? $"receivable.store-{sid:N}", "PSP settlement receivable", nameof(AccountType.Asset)),
            new("COGS", Accounts.CogsStoreFor(sid), "Cost of goods sold", nameof(AccountType.Expense)),
            new("Carrier cost", Accounts.ShippingCostStoreFor(sid), "Carrier shipping cost", nameof(AccountType.Expense)),
            new("Write-offs", Accounts.WriteoffsStoreFor(sid), "Inventory write-offs", nameof(AccountType.Expense)),
            new("Supplier payable", Accounts.SupplierPayableStoreFor(sid), "Owed to suppliers", nameof(AccountType.Liability)),
            new("Carrier payable", Accounts.CarrierPayableStoreFor(sid), "Owed to carriers", nameof(AccountType.Liability)),
        };

        // ADR-0063 § 16: one OSS VAT liability per Member State of consumption the store has posted to (a sub-account of
        // its tax account, {tax}.oss.{CC}) — derived from the postings, since destinations are open-ended.
        var ossPrefix = (projection?.TaxAccountCode ?? $"tax.store-{sid:N}") + Accounts.OssTaxSuffix;
        var ossAccounts = await db.JournalLines.AsNoTracking()
            .Where(l => l.AccountCode.StartsWith(ossPrefix))
            .Select(l => l.AccountCode)
            .Distinct()
            .OrderBy(c => c)
            .ToListAsync(ct);
        rows.AddRange(ossAccounts.Select(code => new ChartAccountDto(
            $"OSS VAT — {code[ossPrefix.Length..]}", code, $"VAT owed to {code[ossPrefix.Length..]} under the Union OSS scheme",
            nameof(AccountType.Liability))));

        // One cash / processing-fee / chargeback-fee account per PSP the store can settle through.
        foreach (var provider in LedgerProviders.Known)
        {
            var name = char.ToUpperInvariant(provider[0]) + provider[1..];
            rows.Add(new ChartAccountDto($"Cash — {name}", Accounts.CashStoreFor(sid, provider), $"Cash settled via {name}", nameof(AccountType.Asset)));
            rows.Add(new ChartAccountDto($"{name} fees", Accounts.FeesStoreFor(sid, provider), $"{name} processing fees", nameof(AccountType.Expense)));
            rows.Add(new ChartAccountDto($"{name} chargeback fees", Accounts.ChargebackFeesStoreFor(sid, provider), $"{name} dispute fees", nameof(AccountType.Expense)));
        }

        return TypedResults.Ok(rows);
    }

    private static async Task<Ok<List<AccountDto>>> ListAccounts(PaymentsDbContext db, CancellationToken ct)
    {
        var accounts = await db.LedgerAccounts.AsNoTracking()
            .Select(a => new AccountDto(a.Code, a.Name, a.Type.ToString()))
            .ToListAsync(ct);
        return TypedResults.Ok(accounts);
    }

    private static async Task<Ok<List<EntryDto>>> ListEntries(
        PaymentsDbContext db, string? reference, string? currency, Guid? storefrontId,
        DateOnly? start, DateOnly? end, CancellationToken ct)
    {
        var query = db.JournalEntries.AsNoTracking().Include(e => e.Lines).AsQueryable();
        if (!string.IsNullOrEmpty(reference))
        {
            query = query.Where(e => e.Reference == reference);
        }

        if (!string.IsNullOrWhiteSpace(currency))
        {
            var code = currency.Trim().ToUpperInvariant();
            query = query.Where(e => e.Currency == code);
        }

        // A storefront isn't a column on the entry — it's encoded in the line account codes
        // (revenue.store-{id}, cash.store-{id}.stripe, …). One order posts one store's lines, so an entry
        // belongs to the store whose token any of its lines carries.
        if (storefrontId is { } sid)
        {
            var token = $"store-{sid:N}";
            query = query.Where(e => e.Lines.Any(l => l.AccountCode.Contains(token)));
        }

        // Date range on CreatedAt (UTC). The dates are inclusive calendar days: end covers the whole day.
        if (start is { } from)
        {
            var fromInstant = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            query = query.Where(e => e.CreatedAt >= fromInstant);
        }

        if (end is { } to)
        {
            var toExclusive = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            query = query.Where(e => e.CreatedAt < toExclusive);
        }

        // Deterministic newest-first order: a secondary key on the time-ordered v7 Id breaks ties when two
        // entries share a CreatedAt (a sale + its COGS/supplier-payable accrual can post the same instant),
        // so this feed — and the admin surfaces that render it (Ledger page, dashboard feed) — are stable
        // and agree on the presentation order rather than tie-breaking arbitrarily.
        var entries = await query.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(200)
            .Select(e => new EntryDto(
                e.Id, e.Description, e.Reference, e.Currency, e.CreatedAt,
                e.Lines.Select(l => new LineDto(l.AccountCode, l.DebitMinor, l.CreditMinor)).ToList()))
            .ToListAsync(ct);
        return TypedResults.Ok(entries);
    }

    /// <summary>
    /// Account balances grouped by (account, currency). A balance is only meaningful per currency —
    /// minor units are not comparable across currencies — so every row carries its currency and totals
    /// are never summed across them. The trial balance holds PER currency (Σ debits = Σ credits).
    /// </summary>
    private static async Task<Ok<List<BalanceDto>>> ListBalances(PaymentsDbContext db, CancellationToken ct)
    {
        var rows = await db.JournalLines.AsNoTracking()
            .GroupBy(l => new { l.AccountCode, l.Currency })
            .Select(g => new BalanceDto(
                g.Key.AccountCode,
                g.Key.Currency,
                g.Sum(x => x.DebitMinor),
                g.Sum(x => x.CreditMinor),
                g.Sum(x => x.DebitMinor) - g.Sum(x => x.CreditMinor)))
            .ToListAsync(ct);
        return TypedResults.Ok(rows
            .OrderBy(b => b.Currency, StringComparer.Ordinal)
            .ThenBy(b => b.AccountCode, StringComparer.Ordinal)
            .ToList());
    }

    /// <summary>
    /// Admin-initiated refund — publishes the single RefundRequested contract that the
    /// ExecuteRefundConsumer acts on (same path the Phase-4 RMA will use). Idempotency-Key required.
    /// The caller must hold <c>payment.refund</c> (refund_permission_enforcement, owner decision 2026-11-04): the
    /// admin role alone is not enough — the Identity PDP decides, and a denial is a 403 + a Denied audit entry.
    /// </summary>
    private static async Task<Results<Accepted<RefundResponse>, BadRequest<string>, ProblemHttpResult>> RequestRefund(
        RefundRequest request, HttpContext http, IPublishEndpoint publisher, PermissionGate permissions, StepUpGate stepUp, PaymentsDbContext db,
        IIdempotencyGuard idempotency, IAuditRecorder audit, ClaimsPrincipal user, IConfiguration config, CancellationToken ct)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrEmpty(key))
        {
            return TypedResults.BadRequest("Idempotency-Key header is required.");
        }

        // An order's checkout payment is named by its order; a renewal / usage charge by its chargeReference
        // (renewal_usage_refund_path) — a usage charge has no order.
        if (request.OrderId == Guid.Empty && string.IsNullOrWhiteSpace(request.ChargeReference))
        {
            return TypedResults.BadRequest("orderId or chargeReference is required.");
        }

        // Before the idempotency guard, so a replayed key never returns a stored refund to a caller who lost the
        // permission since.
        var target = string.IsNullOrWhiteSpace(request.ChargeReference) ? request.OrderId.ToString() : request.ChargeReference.Trim();
        if (await permissions.DenyUnlessAllowedAsync(
                user, RefundPermission, "Refund", target, "payments.refund.request", db, ct) is { } denied)
        {
            return denied;
        }

        // Money leaves: a fresh second-factor verification too (ADR-0085). Before the idempotency guard as well, so a
        // refused attempt stores nothing and the same key works once the operator has stepped up.
        if (stepUp.DenyUnlessFresh(user, "payments.refund.request") is { } stale)
        {
            return stale;
        }

        // Uniform replay protection via the shared guard (plan item 12): the same key returns the
        // stored response; the same key with a different body throws IdempotencyConflictException,
        // which the problem-details handler renders as a 409. The guard's SaveChanges also flushes
        // the outbox publish + audit entry recorded inside the operation, so all commit atomically.
        var response = await idempotency.ExecuteAsync(
            key,
            new { request.OrderId, request.AmountMinor, request.Reason, request.ChargeReference },
            async token =>
            {
                var refundId = Guid.CreateVersion7();
                // An amount-only refund (ADR-0063 P5): no lines, so a credit note spreads it over the invoice in proportion.
                await publisher.Publish(
                    new RefundRequested(
                        refundId, request.OrderId, request.AmountMinor, request.Reason, "admin", request.ChargeReference,
                        Kind: RefundKind.PriceReduction),
                    token);
                // Refund requests carry no tenant, so the entry lands under the configured default
                // tenant — the same default the Audit search (and Mission Control) falls back to.
                await audit.RecordAsync(user.Mutation(
                    DefaultTenantId(config), "Refund", refundId.ToString(), "payments.refund.request", request.Reason), token);
                return new RefundResponse(refundId);
            },
            ct);

        return TypedResults.Accepted((string?)null, response);
    }

    /// <summary>The registry permission every refund-issuing endpoint requires (Identity PermissionRegistry).</summary>
    public const string RefundPermission = "payment.refund";

    private static Guid DefaultTenantId(IConfiguration config) =>
        Guid.TryParse(config["Tenancy:DefaultTenantId"], out var tenantId)
            ? tenantId
            : new Guid("00000000-0000-0000-0000-000000000001");
}

public record AccountDto(string Code, string Name, string Type);
public record ChartAccountDto(string Role, string Code, string Name, string Type);
public record BalanceDto(string AccountCode, string Currency, long DebitMinor, long CreditMinor, long NetMinor);
public record LineDto(string AccountCode, long DebitMinor, long CreditMinor);
public record EntryDto(Guid Id, string Description, string Reference, string Currency, DateTimeOffset CreatedAt, List<LineDto> Lines);
public record RefundRequest([property: Required] Guid OrderId, [property: Range(1, long.MaxValue)] long AmountMinor, [property: Required] string Reason, string? ChargeReference = null);
public record RefundResponse(Guid RefundId);
