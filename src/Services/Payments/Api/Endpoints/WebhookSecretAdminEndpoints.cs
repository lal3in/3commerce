using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.Payments.Api.Endpoints;

/// <summary>
/// Webhook signing-secret registry admin (def_2 / mt6_7). Secrets are pasted from the provider
/// dashboard and NEVER leave this service again — every response is masked. Rotation: create the
/// new secret (both verify), cut the provider over, deactivate the old one.
/// <para>
/// Platform staff only (audit D2, ADR-0092): a signing secret decides which inbound PSP events are believed for every
/// tenant, so the whole group needs the platform-only <c>payment.webhook_secret.manage</c> permission (PDP platform admin
/// or the <c>master</c> role) — checked before the step-up — and every change is audited in its own unit of work. A secret
/// may be bound to a payment account; it then verifies only that account's payments.
/// </para>
/// </summary>
public static class WebhookSecretAdminEndpoints
{
    public const string ManagePermission = "payment.webhook_secret.manage";

    public static IEndpointRouteBuilder MapWebhookSecretAdmin(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/webhook-secrets").WithTags("Admin Webhook Secrets")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy)
            // A group filter runs before the endpoints' own (the step-up): a tenant admin is refused outright, never asked
            // for a second factor first.
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                var gate = http.RequestServices.GetRequiredService<PermissionGate>();
                var db = http.RequestServices.GetRequiredService<PaymentsDbContext>();
                return await gate.DenyUnlessAllowedAsync(
                    http.User, ManagePermission, "WebhookSecret", $"{http.Request.Method} {http.Request.Path}", "payments.webhook_secret.manage",
                    db, http.RequestAborted, platformOnly: true) is { } denied
                    ? denied
                    : await next(context);
            });

        group.MapGet("/", List).WithSummary("List registered signing secrets (masked). Platform staff only (ADR-0092).");
        group.MapPost("/", Create).WithSummary("Register a provider signing secret, for the platform or one payment account (value is never returned). Platform staff only (ADR-0092); needs a fresh MFA step-up (ADR-0085).")
            .RequireStepUp("payments.webhook_secret.register");
        group.MapPost("/{id:guid}/deactivate", Deactivate).WithSummary("Deactivate a secret after rotation cut-over. Platform staff only (ADR-0092); needs a fresh MFA step-up (ADR-0085).")
            .RequireStepUp("payments.webhook_secret.deactivate");
        return app;
    }

    private static async Task<Ok<List<WebhookSecretDto>>> List(
        string? provider, WebhookSecretService service, CancellationToken ct)
    {
        var secrets = await service.ListAsync(provider, ct);
        return TypedResults.Ok(secrets.Select(s =>
            new WebhookSecretDto(s.Id, s.Provider, s.Masked, s.Label, s.Active, s.CreatedAt, s.DeactivatedAt, s.PaymentAccountId)).ToList());
    }

    private static async Task<Results<Created<WebhookSecretDto>, BadRequest<string>>> Create(
        CreateWebhookSecretRequest request, WebhookSecretService service, PaymentsDbContext db, IAuditRecorder audit,
        ClaimsPrincipal user, IConfiguration configuration, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Provider) || string.IsNullOrWhiteSpace(request.Secret))
        {
            return TypedResults.BadRequest("Provider and secret are required.");
        }

        // A secret for an account must name an existing account of the same provider: it will verify only that account's
        // payments. Its tenant is the audit entry's; a platform secret is audited under the operator's own tenant.
        var provider = WebhookSecretService.Normalize(request.Provider);
        var auditTenant = OperatorTenant(user, configuration);
        if (request.PaymentAccountId is { } accountId)
        {
            var account = await db.PaymentAccounts.AsNoTracking()
                .Where(a => a.Id == accountId)
                .Select(a => new { a.TenantId, a.Provider })
                .SingleOrDefaultAsync(ct);
            if (account is null || WebhookSecretService.Normalize(account.Provider) != provider)
            {
                return TypedResults.BadRequest($"No {provider} payment account {accountId}.");
            }

            auditTenant = account.TenantId;
        }

        var created = service.Add(provider, request.Secret, request.Label, request.PaymentAccountId);
        await audit.RecordAsync(user.Mutation(auditTenant, "WebhookSecret", created.Id.ToString(), "payments.webhook_secret.register",
            $"{provider} secret for {(created.PaymentAccountId is { } a ? $"account {a}" : "the platform")}{(created.Label is { } l ? $" ({l})" : "")}"), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/admin/webhook-secrets/{created.Id}",
            new WebhookSecretDto(created.Id, created.Provider, created.Masked, created.Label, created.Active, created.CreatedAt, created.DeactivatedAt, created.PaymentAccountId));
    }

    private static async Task<Results<NoContent, NotFound>> Deactivate(
        Guid id, WebhookSecretService service, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user,
        IConfiguration configuration, CancellationToken ct)
    {
        if (await service.DeactivateAsync(id, ct) is not { } secret)
        {
            return TypedResults.NotFound();
        }

        var tenant = secret.PaymentAccountId is { } accountId
            ? await db.PaymentAccounts.Where(a => a.Id == accountId).Select(a => (Guid?)a.TenantId).SingleOrDefaultAsync(ct)
            : null;
        await audit.RecordAsync(user.Mutation(tenant ?? OperatorTenant(user, configuration), "WebhookSecret", secret.Id.ToString(),
            "payments.webhook_secret.deactivate",
            $"{secret.Provider} secret for {(secret.PaymentAccountId is { } a ? $"account {a}" : "the platform")}{(secret.Label is { } l ? $" ({l})" : "")}"), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    // The operator's own tenant (gateway-minted claim), else the configured default tenant.
    private static Guid OperatorTenant(ClaimsPrincipal user, IConfiguration configuration) =>
        Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) ? tenant : CheckoutSettlement.HostDefaultTenantId(configuration);
}

/// <param name="PaymentAccountId">The payment account whose endpoint the secret signs for; omit for a platform secret.</param>
public record CreateWebhookSecretRequest(
    [property: Required, MaxLength(32)] string Provider,
    [property: Required, MaxLength(256)] string Secret,
    [property: MaxLength(128)] string? Label = null,
    Guid? PaymentAccountId = null);

/// <param name="PaymentAccountId">The payment account the secret signs for; null = a platform secret (ADR-0092).</param>
public record WebhookSecretDto(
    Guid Id, string Provider, string Masked, string? Label, bool Active,
    DateTimeOffset CreatedAt, DateTimeOffset? DeactivatedAt, Guid? PaymentAccountId = null);
