using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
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
            .WithSummary("Refund an order's payment, or a renewal / usage charge by chargeReference. Requires the payment.refund permission (403 without it) and a fresh MFA step-up (403 step_up_required, ADR-0085). A disputed, charged-back or voided payment is 409 payment_not_refundable (ADR-0094).")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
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
    private static async Task<Results<Ok<List<ChartAccountDto>>, NotFound, ProblemHttpResult>> StorefrontChart(
        Guid storefrontId, Guid? tenantId, ClaimsPrincipal user, PaymentsDbContext db, IConfiguration config, CancellationToken ct)
    {
        // Another tenant's store is not yours to chart (ADR-0091): 404.
        if (await ViewAsync(user, tenantId, db, config, ct) is not { } view)
        {
            return AdminTenant.Forbidden("You cannot act for that tenant.");
        }

        if (!view.Covers(storefrontId))
        {
            return TypedResults.NotFound();
        }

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

    private static async Task<Results<Ok<List<AccountDto>>, ProblemHttpResult>> ListAccounts(
        Guid? tenantId, ClaimsPrincipal user, PaymentsDbContext db, IConfiguration config, CancellationToken ct)
    {
        if (await ViewAsync(user, tenantId, db, config, ct) is not { } view)
        {
            return AdminTenant.Forbidden("You cannot act for that tenant.");
        }

        var accounts = await view.Accounts(db.LedgerAccounts.AsNoTracking())
            .Select(a => new AccountDto(a.Code, a.Name, a.Type.ToString()))
            .ToListAsync(ct);
        return TypedResults.Ok(accounts);
    }

    private static async Task<Results<Ok<List<EntryDto>>, ProblemHttpResult>> ListEntries(
        PaymentsDbContext db, string? reference, string? currency, Guid? storefrontId,
        DateOnly? start, DateOnly? end, Guid? tenantId, ClaimsPrincipal user, IConfiguration config, CancellationToken ct)
    {
        // Only the acting tenant's books (ADR-0091): its stores' postings (plus the shared legacy accounts for the host
        // default tenant). The tenant is the caller's claim; a named one only when the caller may act for it.
        if (await ViewAsync(user, tenantId, db, config, ct) is not { } view)
        {
            return AdminTenant.Forbidden("You cannot act for that tenant.");
        }

        var query = view.Entries(db.JournalEntries.AsNoTracking().Include(e => e.Lines));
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
    private static async Task<Results<Ok<List<BalanceDto>>, ProblemHttpResult>> ListBalances(
        Guid? tenantId, string? cursor, int? limit, ClaimsPrincipal user, PaymentsDbContext db, IConfiguration config,
        HttpResponse response, CancellationToken ct)
    {
        if (await ViewAsync(user, tenantId, db, config, ct) is not { } view)
        {
            return AdminTenant.Forbidden("You cannot act for that tenant.");
        }

        var rows = await view.Lines(db.JournalLines.AsNoTracking())
            .GroupBy(l => new { l.AccountCode, l.Currency })
            .Select(g => new BalanceDto(
                g.Key.AccountCode,
                g.Key.Currency,
                g.Sum(x => x.DebitMinor),
                g.Sum(x => x.CreditMinor),
                g.Sum(x => x.DebitMinor) - g.Sum(x => x.CreditMinor)))
            .ToListAsync(ct);
        // Paged (audit E12, ADR-0103): the grouping is the database's job, the (currency, account) walk is a keyset over
        // its result — ?cursor=&limit= (default and max 200), the next cursor in X-Next-Cursor.
        var sorted = rows
            .OrderBy(b => b.Currency, StringComparer.Ordinal)
            .ThenBy(b => b.AccountCode, StringComparer.Ordinal)
            .ToList();
        var page = KeysetPaging.Slice(sorted, b => $"{b.Currency}:{b.AccountCode}", cursor, KeysetPaging.ClampLimit(limit, 200, 200));
        KeysetPaging.WriteNextCursor(response, page.NextCursor);
        return TypedResults.Ok(page.Items.ToList());
    }

    /// <summary>
    /// Admin-initiated refund — publishes the single RefundRequested contract that the
    /// ExecuteRefundConsumer acts on (same path the Phase-4 RMA will use). Idempotency-Key required.
    /// The caller must hold <c>payment.refund</c> (refund_permission_enforcement, owner decision 2026-11-04): the
    /// admin role alone is not enough — the Identity PDP decides, and a denial is a 403 + a Denied audit entry.
    /// </summary>
    private static async Task<Results<Accepted<RefundResponse>, BadRequest<string>, ProblemHttpResult>> RequestRefund(
        RefundRequest request, HttpContext http, IPublishEndpoint publisher, PermissionGate permissions, StepUpGate stepUp, PaymentsDbContext db,
        IIdempotencyGuard idempotency, IAuditRecorder audit, ClaimsPrincipal user, ILoggerFactory loggers, CancellationToken ct)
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

        // The payment must be one the caller may act for (audit D1, ADR-0091): their own tenant's, or any tenant's for platform
        // staff. Another tenant's payment — or none at all — is a 404, so an order id from another tenant is never confirmed
        // to exist. Before the idempotency guard: a replayed key never refunds a payment the caller cannot reach.
        var chargeReference = string.IsNullOrWhiteSpace(request.ChargeReference) ? null : request.ChargeReference.Trim();
        var payment = await (chargeReference is null
                ? db.Payments.AsNoTracking().Where(p => p.OrderId == request.OrderId && p.Kind == PaymentKind.Order)
                : db.Payments.AsNoTracking().Where(p =>
                    p.ChargeReference == chargeReference && (request.OrderId == Guid.Empty || p.OrderId == request.OrderId)))
            .Select(p => new { p.Id, p.TenantId, p.Status })
            .SingleOrDefaultAsync(ct);
        if (payment is null || !AdminTenant.Owns(user, payment.TenantId))
        {
            if (payment is not null)
            {
                loggers.CreateLogger("ThreeCommerce.Payments.Security").LogWarning(
                    "Security: refund of payment {PaymentId} (tenant {PaymentTenant}) refused for user {UserId} of tenant {CallerTenant}",
                    payment.Id, payment.TenantId, user.FindFirstValue("sub"), user.FindFirstValue("tenant"));
            }

            return TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Payment not found",
                detail: chargeReference is null
                    ? "No payment of this order can be refunded by you."
                    : $"No charge {chargeReference} can be refunded by you.");
        }

        // A disputed, charged-back or voided payment is not refundable (audit E1 / money F2, ADR-0094): said at once, so the
        // operator sees why (the refund consumer refuses it too, for every other path and for a status that changes after
        // this read). Before the idempotency guard, so nothing is stored and the same key works once the dispute is won.
        if (payment.Status is PaymentStatus.Disputed or PaymentStatus.Chargeback or PaymentStatus.Voided)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Payment not refundable",
                detail: payment.Status == PaymentStatus.Voided
                    ? "The payment was voided before it was captured: there is nothing to refund."
                    : ThreeCommerce.Payments.Infrastructure.Consumers.ExecuteRefundConsumer.DisputedDetail(payment.Status),
                extensions: new Dictionary<string, object?> { ["errorCode"] = "payment_not_refundable", ["paymentStatus"] = (int)payment.Status });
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
                // Bound to the payment's tenant (ADR-0091): the refund consumer refunds only a payment of that tenant.
                await publisher.Publish(
                    new RefundRequested(
                        refundId, request.OrderId, request.AmountMinor, request.Reason, "admin", request.ChargeReference,
                        Kind: RefundKind.PriceReduction, TenantId: payment.TenantId),
                    token);
                // Recorded under the payment's tenant, so it lands on that tenant's audit timeline (ADR-0091).
                await audit.RecordAsync(user.Mutation(
                    payment.TenantId, "Refund", refundId.ToString(), "payments.refund.request", request.Reason), token);
                return new RefundResponse(refundId);
            },
            ct);

        return TypedResults.Accepted((string?)null, response);
    }

    /// <summary>
    /// The acting tenant's view of the ledger (ADR-0091), or null when the caller may not act for the tenant it names (or
    /// carries none) — the caller then answers <c>403 tenant_forbidden</c>.
    /// </summary>
    private static async Task<LedgerTenantView?> ViewAsync(
        ClaimsPrincipal user, Guid? requested, PaymentsDbContext db, IConfiguration config, CancellationToken ct) =>
        AdminTenant.Resolve(user, requested, out var tenant) is null
            ? await LedgerTenantView.ForAsync(db, tenant, CheckoutSettlement.HostDefaultTenantId(config), ct)
            : null;

    /// <summary>The registry permission every refund-issuing endpoint requires (Identity PermissionRegistry).</summary>
    public const string RefundPermission = "payment.refund";
}

public record AccountDto(string Code, string Name, string Type);
public record ChartAccountDto(string Role, string Code, string Name, string Type);
public record BalanceDto(string AccountCode, string Currency, long DebitMinor, long CreditMinor, long NetMinor);
public record LineDto(string AccountCode, long DebitMinor, long CreditMinor);
public record EntryDto(Guid Id, string Description, string Reference, string Currency, DateTimeOffset CreatedAt, List<LineDto> Lines);
public record RefundRequest([property: Required] Guid OrderId, [property: Range(1, long.MaxValue)] long AmountMinor, [property: Required] string Reason, string? ChargeReference = null);
public record RefundResponse(Guid RefundId);
