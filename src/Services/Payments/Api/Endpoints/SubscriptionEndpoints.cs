using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.Payments.Api.Endpoints;

/// <summary>Scheduled-job run history (mt6_3): operator visibility into the recurring jobs.</summary>
public static class JobRunEndpoints
{
    public static IEndpointRouteBuilder MapJobRuns(this IEndpointRouteBuilder app)
    {
        app.MapGet("/admin/jobs/runs", async (string? job, IJobRunStore store, CancellationToken ct) =>
            {
                var runs = await store.RecentAsync(job, 50, ct);
                return TypedResults.Ok(runs.Select(r => new JobRunDto(
                    r.Id, r.JobName, r.Status.ToString(), r.StartedAt, r.CompletedAt, r.Error)).ToList());
            })
            .WithTags("Jobs")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);
        return app;
    }
}

public record JobRunDto(Guid Id, string JobName, string Status, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, string? Error);

/// <summary>Subscriptions (mt7_3): operator visibility + renew / cancel. Renewals charge via the rail.</summary>
public static class SubscriptionEndpoints
{
    public static IEndpointRouteBuilder MapSubscriptions(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/subscriptions").WithTags("Subscriptions")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/", List);
        group.MapGet("/{id:guid}", Detail);
        group.MapPost("/{id:guid}/renew", Renew)
            .WithSummary("Charge the current period now. Requires the subscription.manage permission, a fresh MFA step-up (ADR-0085) and an Idempotency-Key; a period that has not ended needs billEarly=true (409 renewal_not_due otherwise), a cancelled subscription is 409 subscription_cancelled, a renewal already running is 409 renewal_in_progress (ADR-0096).");
        group.MapPost("/{id:guid}/cancel", Cancel)
            .WithSummary("Cancel: no further renewals; an attempt still waiting for 3-D Secure is cancelled at the provider. Requires the subscription.manage permission (ADR-0096).");

        // Customer "my subscriptions" (mt7_6): scoped to the signed-in customer's tenant + email claims.
        app.MapGet("/me/subscriptions", Mine).WithTags("Subscriptions")
            .RequireAuthorization(InternalClaimsAuth.CustomerPolicy)
            .RequireVerifiedEmail(); // audit F-C (ADR-0099): email-keyed data needs a verified email

        // The storefront "complete payment" page (owner decision 2026-10-27, ADR-0057 amendment): what a past-due
        // renewal owes, and the customer's own attempt to pay it (on-session — 3-D Secure — optionally on another card).
        app.MapGet("/me/subscriptions/{id:guid}", MineDetail).WithTags("Subscriptions")
            .WithSummary("The signed-in customer's subscription with what its current period owes")
            .RequireAuthorization(InternalClaimsAuth.CustomerPolicy)
            .RequireVerifiedEmail(); // audit F-C (ADR-0099): email-keyed data needs a verified email
        app.MapPost("/me/subscriptions/{id:guid}/pay", Pay).WithTags("Subscriptions")
            .WithSummary("Pay a past-due renewal now (Idempotency-Key required)")
            .RequireAuthorization(InternalClaimsAuth.CustomerPolicy)
            .RequireVerifiedEmail(); // audit F-C (ADR-0099): email-keyed data needs a verified email

        // Dev/test only: renew with a LocalMock scenario (Requires3ds / DeclinedCard …) to put a subscription past due.
        app.MapPost("/dev/subscriptions/{id:guid}/renew", DevRenew).WithTags("Dev").ExcludeFromDescription();
        return app;
    }

    private static async Task<Results<Ok<MySubscriptionDto>, NotFound, UnauthorizedHttpResult>> MineDetail(
        Guid id, ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct)
    {
        if (!CustomerClaims.TryRead(user, out var tenantId, out var email))
        {
            return TypedResults.Unauthorized();
        }

        var subscription = await subscriptions.GetForCustomerAsync(tenantId, email, id, ct);
        return subscription is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(await ToMineAsync(subscription, subscriptions, ct));
    }

    private static async Task<Results<Ok<PaySubscriptionResponse>, NotFound, UnauthorizedHttpResult, ProblemHttpResult>> Pay(
        Guid id, PaySubscriptionRequest request, HttpContext http, ClaimsPrincipal user, SubscriptionService subscriptions,
        IIdempotencyGuard idempotency, CancellationToken ct)
    {
        if (!CustomerClaims.TryRead(user, out var tenantId, out var email) || !Guid.TryParse(user.FindFirstValue("sub"), out var userId))
        {
            return TypedResults.Unauthorized();
        }

        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key))
        {
            return TypedResults.Problem("Idempotency-Key header is required.", statusCode: StatusCodes.Status400BadRequest, title: "Idempotency-Key required");
        }

        if (await subscriptions.GetForCustomerAsync(tenantId, email, id, ct) is null)
        {
            return TypedResults.NotFound(); // not yours (or none) — 404, never 403
        }

        // A replayed key returns the stored answer (a double submit never pays twice). The client secret of a 3-D
        // Secure answer is handed out once and never stored.
        string? clientSecret = null;
        var response = await idempotency.ExecuteAsync(
            $"subscription-pay:{id}:{key}",
            new { id, request.SavedPaymentMethodId },
            async token =>
            {
                var result = await subscriptions.PayAsync(tenantId, email, userId, id, request.SavedPaymentMethodId, token)
                    ?? throw new InvalidOperationException($"subscription {id} vanished during payment");
                clientSecret = result.ClientSecret;
                return new PaySubscriptionResponse(
                    result.Outcome, result.PaymentIntentId, result.Subscription.Status.ToString(), null);
            },
            ct);

        return response.Outcome switch
        {
            SubscriptionPayOutcome.NotPastDue => TypedResults.Problem(
                "This subscription has nothing to pay.", statusCode: StatusCodes.Status409Conflict, title: "Subscription not past due",
                extensions: new Dictionary<string, object?> { ["outcome"] = (int)response.Outcome }),
            SubscriptionPayOutcome.UnknownPaymentMethod => TypedResults.Problem(
                "That card is not one of your saved cards.", statusCode: StatusCodes.Status422UnprocessableEntity, title: "Unknown payment method",
                extensions: new Dictionary<string, object?> { ["outcome"] = (int)response.Outcome }),
            _ => TypedResults.Ok(response with { ClientSecret = clientSecret }),
        };
    }

    private static async Task<Results<Ok<SubscriptionDto>, NotFound>> DevRenew(
        Guid id, Guid? tenantId, MockScenario? scenario, IHostEnvironment env, SubscriptionService subscriptions, IConfiguration config,
        CancellationToken ct)
    {
        if (!env.IsDevelopment())
        {
            return TypedResults.NotFound();
        }

        var subscription = await subscriptions.RenewAsync(tenantId ?? DefaultTenantId(config), id, ct, scenario);
        return subscription is null ? TypedResults.NotFound() : TypedResults.Ok(ToDto(subscription));
    }

    private static async Task<MySubscriptionDto> ToMineAsync(Subscription s, SubscriptionService subscriptions, CancellationToken ct) =>
        new(s.Id, s.OrderId, s.ProductId, s.VariantId, s.BillingPeriod.ToString(), s.PriceMinor, s.Quantity, s.Currency, s.Status.ToString(),
            s.CurrentPeriodStart, s.CurrentPeriodEnd,
            s.Status == SubscriptionStatus.PastDue ? await subscriptions.AmountDueAsync(s, ct) ?? s.PriceMinor : null,
            s.LastFailureReason, s.NextRetryAt, s.CancelsAfter);

    private static async Task<Results<Ok<List<SubscriptionDto>>, UnauthorizedHttpResult>> Mine(
        ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct)
    {
        if (!CustomerClaims.TryRead(user, out var tenantId, out var email))
        {
            return TypedResults.Unauthorized();
        }

        var list = await subscriptions.ListAsync(tenantId, email, ct);
        return TypedResults.Ok(list.Select(ToDto).ToList());
    }

    // The operator endpoints act for the caller's own tenant; a named ?tenantId only when the caller may act for it (audit D1,
    // ADR-0091: 403 tenant_forbidden otherwise). Another tenant's subscription is simply not found in the acting tenant.
    private static async Task<Results<Ok<List<SubscriptionDto>>, ProblemHttpResult>> List(
        Guid? tenantId, string? email, ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var list = await subscriptions.ListAsync(tenant, email, ct);
        return TypedResults.Ok(list.Select(ToDto).ToList());
    }

    private static async Task<Results<Ok<SubscriptionDetailDto>, NotFound, ProblemHttpResult>> Detail(
        Guid id, Guid? tenantId, ClaimsPrincipal user, SubscriptionService subscriptions, PaymentsDbContext db, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var subscription = await subscriptions.GetAsync(tenant, id, ct);
        if (subscription is null)
        {
            return TypedResults.NotFound();
        }

        // Each settled renewal's own payment (renewal_usage_refund_path): its chargeReference is what POST /admin/refunds
        // names to refund that period; period 1 was paid by the order (refund it by orderId).
        var charges = await db.Payments.AsNoTracking()
            .Where(p => p.SubscriptionId == subscription.Id && p.Kind == PaymentKind.Renewal && p.TenantId == subscription.TenantId)
            .ToDictionaryAsync(p => p.ChargeReference!, ct);
        return TypedResults.Ok(ToDetailDto(subscription, charges));
    }

    /// <summary>
    /// An operator's Renew (audit E3 / money F13, ADR-0096). Gates, in order, each before anything is charged or stored
    /// under the key: the Idempotency-Key (400), the <c>subscription.manage</c> permission (403 + Denied audit), a fresh
    /// step-up (403 step_up_required), the acting tenant (403 / 404), one renewal of the subscription at a time (409
    /// renewal_in_progress). Then, under the idempotency guard (a replayed key returns the stored answer — a double click
    /// charges once): a cancelled subscription is refused (409 subscription_cancelled), and a period that has not ended
    /// only with <paramref name="billEarly"/> (409 renewal_not_due). The audit entry commits with the charge's outcome.
    /// </summary>
    private static async Task<Results<Ok<SubscriptionDto>, NotFound, BadRequest<string>, ProblemHttpResult>> Renew(
        Guid id, Guid? tenantId, bool? billEarly, HttpContext http, SubscriptionService subscriptions, PaymentsDbContext db,
        PermissionGate permissions, StepUpGate stepUp, IIdempotencyGuard idempotency, IAuditRecorder audit, ClaimsPrincipal user,
        CancellationToken ct)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key))
        {
            return TypedResults.BadRequest("Idempotency-Key header is required.");
        }

        if (await permissions.DenyUnlessAllowedAsync(
                user, ManagePermission, "Subscription", id.ToString(), "payments.subscription.renew", db, ct) is { } denied)
        {
            return denied;
        }

        // A renewal moves money: a fresh second factor too (ADR-0085), before the key stores anything.
        if (stepUp.DenyUnlessFresh(user, "payments.subscription.renew") is { } stale)
        {
            return stale;
        }

        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        if (await subscriptions.GetAsync(tenant, id, ct) is null)
        {
            return TypedResults.NotFound();
        }

        await using var chargeLock = await SubscriptionChargeLock.TryAcquireAsync(db, id, ct);
        if (chargeLock is null)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Renewal in progress",
                detail: "This subscription is being renewed right now; nothing more was charged. Refresh to see the outcome.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = "renewal_in_progress" });
        }

        var early = billEarly == true;
        var response = await idempotency.ExecuteAsync(
            $"subscription-renew:{id}:{key}",
            new { id, billEarly = early },
            async token =>
            {
                var result = await subscriptions.RenewForOperatorAsync(
                        tenant, id, early,
                        // Timeline visibility (mc1) + the admin-mutation rule: recorded in the SAME unit of work as the charge's
                        // outcome (the renewal + its ledger entry, or the dunning), carrying the resulting status.
                        (subscription, t) => audit.RecordAsync(user.Mutation(
                            subscription.TenantId, "Subscription", subscription.Id.ToString(), "payments.subscription.renew",
                            early ? $"{subscription.Status} (billed early)" : subscription.Status.ToString()), t),
                        token)
                    ?? throw new InvalidOperationException($"subscription {id} vanished during renewal");
                return new RenewSubscriptionResponse(result.Outcome, ToDto(result.Subscription));
            },
            ct);

        return response.Outcome switch
        {
            SubscriptionRenewOutcome.NotDue => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Renewal not due",
                detail: $"The current period runs until {response.Subscription.CurrentPeriodEnd:O}. Confirm billing early (billEarly=true) to charge it now.",
                extensions: new Dictionary<string, object?>
                {
                    ["errorCode"] = "renewal_not_due",
                    ["currentPeriodEnd"] = response.Subscription.CurrentPeriodEnd,
                }),
            SubscriptionRenewOutcome.Cancelled => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "Subscription cancelled",
                detail: "A cancelled subscription is never charged.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = "subscription_cancelled" }),
            _ => TypedResults.Ok(response.Subscription),
        };
    }

    private static async Task<Results<Ok<SubscriptionDto>, NotFound, ProblemHttpResult>> Cancel(
        Guid id, Guid? tenantId, SubscriptionService subscriptions, PaymentsDbContext db, PermissionGate permissions,
        IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        if (await permissions.DenyUnlessAllowedAsync(
                user, ManagePermission, "Subscription", id.ToString(), "payments.subscription.cancel", db, ct) is { } denied)
        {
            return denied;
        }

        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        // The audit entry commits with the cancellation (the admin-mutation rule), not in a second SaveChanges.
        var subscription = await subscriptions.CancelAsync(tenant, id, ct, (s, t) => audit.RecordAsync(user.Mutation(
            s.TenantId, "Subscription", s.Id.ToString(), "payments.subscription.cancel", s.Status.ToString()), t));
        return subscription is null ? TypedResults.NotFound() : TypedResults.Ok(ToDto(subscription));
    }

    /// <summary>The registry permission an operator's Renew and Cancel require (Identity PermissionRegistry, ADR-0096).</summary>
    public const string ManagePermission = "subscription.manage";

    private static Guid DefaultTenantId(IConfiguration config) =>
        Guid.TryParse(config["Tenancy:DefaultTenantId"], out var tenantId)
            ? tenantId
            : new Guid("00000000-0000-0000-0000-000000000001");

    private static SubscriptionDto ToDto(Subscription s) =>
        new(s.Id, s.OrderId, s.StorefrontId, s.CustomerEmail, s.ProductId, s.VariantId, s.BillingPeriod.ToString(), s.PriceMinor, s.Currency,
            s.Status.ToString(), s.CurrentPeriodStart, s.CurrentPeriodEnd, s.CreatedAt, s.UpdatedAt, s.Quantity,
            s.LastFailureReason, s.NextRetryAt, s.CancelsAfter);

    private static SubscriptionDetailDto ToDetailDto(Subscription s, IReadOnlyDictionary<string, Payment> charges) =>
        new(s.Id, s.TenantId, s.OrderId, s.StorefrontId, s.CustomerEmail, s.ProductId, s.VariantId, s.BillingPeriod.ToString(), s.PriceMinor,
            s.Currency, s.Status.ToString(), s.CurrentPeriodStart, s.CurrentPeriodEnd, s.CreatedAt, s.UpdatedAt,
            s.Renewals.OrderBy(r => r.Sequence)
                .Select(r => charges.TryGetValue($"renew-{s.Id}-{r.Sequence}", out var p)
                    ? new RenewalDto(r.Sequence, r.PeriodStart, r.PeriodEnd, r.AmountMinor, r.Currency, r.RecordedAt,
                        p.ChargeReference, p.PaymentIntentId, p.TaxMinor, p.RefundedMinor, p.Status, p.DisputeStatus)
                    : new RenewalDto(r.Sequence, r.PeriodStart, r.PeriodEnd, r.AmountMinor, r.Currency, r.RecordedAt))
                .ToList(),
            s.Quantity, s.LastFailureReason, s.NextRetryAt, s.CancelsAfter);
}

/// <summary>A subscription. <c>PriceMinor</c> is each renewal's price for all <c>Quantity</c> units (appended, ADR-0057 amendment 2026-10-27).</summary>
public record SubscriptionDto(
    Guid Id, Guid OrderId, Guid? StorefrontId, string CustomerEmail, Guid ProductId, Guid? VariantId, string BillingPeriod, long PriceMinor, string Currency,
    string Status, DateTimeOffset CurrentPeriodStart, DateTimeOffset CurrentPeriodEnd, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    int Quantity = 1, string? FailureReason = null, DateTimeOffset? NextRetryAt = null, DateTimeOffset? CancelsAfter = null);

/// <summary>
/// One period of a subscription's history. A settled renewal (period 2 on) also carries its own payment
/// (appended, renewal_usage_refund_path): <c>ChargeReference</c> is what <c>POST /admin/refunds</c> names to refund it,
/// <c>TaxMinor</c> the tax its journal entry booked, <c>RefundedMinor</c> how much is already refunded, and the payment's
/// <c>PaymentStatus</c> / <c>DisputeStatus</c> (numbers). Null for period 1 (the order paid it) and for renewals settled
/// before payments were recorded per charge.
/// </summary>
public record RenewalDto(
    int Sequence, DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd, long AmountMinor, string Currency, DateTimeOffset RecordedAt,
    string? ChargeReference = null, string? PaymentIntentId = null, long? TaxMinor = null, long? RefundedMinor = null,
    PaymentStatus? PaymentStatus = null, DisputeStatus? DisputeStatus = null);

public record SubscriptionDetailDto(
    Guid Id, Guid TenantId, Guid OrderId, Guid? StorefrontId, string CustomerEmail, Guid ProductId, Guid? VariantId, string BillingPeriod, long PriceMinor,
    string Currency, string Status, DateTimeOffset CurrentPeriodStart, DateTimeOffset CurrentPeriodEnd, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, IReadOnlyList<RenewalDto> Renewals, int Quantity = 1,
    string? FailureReason = null, DateTimeOffset? NextRetryAt = null, DateTimeOffset? CancelsAfter = null);

/// <summary>
/// The customer's own subscription for the "complete payment" page. <c>AmountDueMinor</c> (past due only) is what the
/// unpaid period charges — the pinned price + any added tax, the same for every attempt. <c>FailureReason</c>:
/// RequiresAction / Failed / Cancelled / Error. <c>NextRetryAt</c>: the next scheduled retry; <c>CancelsAfter</c>: when
/// an unpaid period cancels the subscription.
/// </summary>
public record MySubscriptionDto(
    Guid Id, Guid OrderId, Guid ProductId, Guid? VariantId, string BillingPeriod, long PriceMinor, int Quantity, string Currency, string Status,
    DateTimeOffset CurrentPeriodStart, DateTimeOffset CurrentPeriodEnd, long? AmountDueMinor, string? FailureReason,
    DateTimeOffset? NextRetryAt, DateTimeOffset? CancelsAfter);

/// <summary>What an operator's Renew stored under its Idempotency-Key: the outcome (a number) and the subscription after it.</summary>
public record RenewSubscriptionResponse(SubscriptionRenewOutcome Outcome, SubscriptionDto Subscription);

/// <summary>Optionally pay with (and from now on renew on) another of the customer's saved cards.</summary>
public record PaySubscriptionRequest(Guid? SavedPaymentMethodId);

/// <summary>
/// The pay attempt: <c>Outcome</c> crosses as a NUMBER (1 Paid, 2 RequiresAction, 3 Declined, 4 ProviderUnavailable);
/// <c>Status</c> is the subscription's status after it. On RequiresAction, <c>PaymentIntentId</c> + <c>ClientSecret</c>
/// let the client complete 3-D Secure (the secret is returned once, never on an idempotent replay).
/// </summary>
public record PaySubscriptionResponse(SubscriptionPayOutcome Outcome, string? PaymentIntentId, string Status, string? ClientSecret);
