using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.Payments.Api.Endpoints;

/// <summary>
/// Admin management of supplier payout setup (aui_10): tokenized/masked supplier bank accounts plus
/// payout instructions. Raw bank details never enter this service; callers provide a vault token ref
/// and masked display values only.
/// </summary>
public static class SupplierPayoutAdminEndpoints
{
    public static IEndpointRouteBuilder MapSupplierPayouts(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/supplier-payouts").WithTags("Admin Supplier Payouts")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/bank-accounts", ListBankAccounts);
        group.MapPost("/bank-accounts", CreateBankAccount);
        group.MapPut("/bank-accounts/{id:guid}", UpdateBankAccount);
        // Approving a payout bank account routes supplier money: a fresh MFA step-up (ADR-0085).
        group.MapPost("/bank-accounts/{id:guid}/approve", ApproveBankAccount).RequireStepUp("payments.supplier_bank_account.approve");
        group.MapPost("/bank-accounts/{id:guid}/reject", RejectBankAccount);
        group.MapPost("/bank-accounts/{id:guid}/archive", ArchiveBankAccount);

        group.MapGet("/instructions", ListInstructions);
        group.MapPost("/instructions", CreateInstruction);
        group.MapPut("/instructions/{id:guid}", UpdateInstruction);
        group.MapPost("/instructions/{id:guid}/deactivate", DeactivateInstruction);
        return app;
    }

    // Tenant binding (audit D1, ADR-0091): lists and creates act for the caller's own tenant — a named tenantId only when the
    // caller may act for it (403 otherwise); a row of another tenant loaded by id is not found (404).
    private static async Task<Results<Ok<List<SupplierBankAccountDto>>, ProblemHttpResult>> ListBankAccounts(
        Guid? tenantId, Guid? supplierEntityId, ClaimsPrincipal user, PaymentsDbContext db, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var query = db.SupplierBankAccounts.AsNoTracking().Where(a => a.TenantId == tenant);
        if (supplierEntityId is not null)
        {
            query = query.Where(a => a.SupplierEntityId == supplierEntityId);
        }

        var accounts = await query
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => ToDto(a))
            .ToListAsync(ct);
        return TypedResults.Ok(accounts);
    }

    private static async Task<Results<Created<SupplierBankAccountDto>, ProblemHttpResult>> CreateBankAccount(
        CreateSupplierBankAccountRequest request, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, request.TenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        if (Operator(user) is not { } maker)
        {
            return NoOperator();
        }

        // The creator is recorded: they can never approve this account themselves (four-eyes, ADR-0091).
        var account = SupplierBankAccount.Create(
            tenant, request.SupplierEntityId, request.AccountName, request.BankCountry,
            request.RoutingNumberMasked, request.AccountNumberMasked, request.AccountTokenRef, DateTimeOffset.UtcNow, maker);

        db.SupplierBankAccounts.Add(account);
        await audit.RecordAsync(user.Mutation(
            account.TenantId, "SupplierBankAccount", account.Id.ToString(), "payments.supplier_bank_account.create", account.AccountName), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/admin/supplier-payouts/bank-accounts/{account.Id}", ToDto(account));
    }

    // Edits label/masked fields only — raw bank details never enter this service. Changing the banking
    // identity (country/masked routing/masked account/token) resets an approved account to
    // PendingApproval (domain rule), so a re-keyed account is always re-verified before it can pay out.
    private static async Task<Results<Ok<SupplierBankAccountDto>, NotFound, Conflict<string>, ProblemHttpResult>> UpdateBankAccount(
        Guid id, UpdateSupplierBankAccountRequest request, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        var account = await db.SupplierBankAccounts.SingleOrDefaultAsync(a => a.Id == id, ct);
        if (account is null || !AdminTenant.Owns(user, account.TenantId))
        {
            return TypedResults.NotFound();
        }

        if (Operator(user) is not { } editor)
        {
            return NoOperator();
        }

        try
        {
            // The editor is recorded: they can never approve the account they changed (four-eyes, ADR-0091).
            account.UpdateDetails(
                request.AccountName, request.BankCountry, request.RoutingNumberMasked,
                request.AccountNumberMasked, request.AccountTokenRef, editor);
        }
        catch (SupplierPayableRuleException ex)
        {
            return TypedResults.Conflict(ex.Message);
        }

        await audit.RecordAsync(user.Mutation(
            account.TenantId, "SupplierBankAccount", account.Id.ToString(), "payments.supplier_bank_account.update", account.AccountName), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToDto(account));
    }

    // Four-eyes (ADR-0091): the approver is neither the account's creator nor its last editor — else 403 four_eyes_required.
    private static async Task<Results<Ok<SupplierBankAccountDto>, NotFound, Conflict<string>, ProblemHttpResult>> ApproveBankAccount(
        Guid id, PayoutDecisionRequest request, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        if (Operator(user) is not { } approver)
        {
            return NoOperator();
        }

        return await TransitionBankAccount(id, "approve", db, audit, user, a => a.Approve(approver, request.Reason, DateTimeOffset.UtcNow), ct);
    }

    /// <summary>The problem <c>errorCode</c> of an approval by the account's own creator or last editor.</summary>
    public const string FourEyesErrorCode = "four_eyes_required";

    private static Guid? Operator(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub"), out var id) && id != Guid.Empty ? id : null;

    private static ProblemHttpResult NoOperator() =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "Operator required",
            detail: "Payout bank accounts are changed and approved only by an identified operator.");

    private static Task<Results<Ok<SupplierBankAccountDto>, NotFound, Conflict<string>, ProblemHttpResult>> RejectBankAccount(
        Guid id, PayoutDecisionRequest request, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct) =>
        TransitionBankAccount(id, "reject", db, audit, user, a => a.Reject(request.Reason), ct);

    private static Task<Results<Ok<SupplierBankAccountDto>, NotFound, Conflict<string>, ProblemHttpResult>> ArchiveBankAccount(
        Guid id, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct) =>
        TransitionBankAccount(id, "archive", db, audit, user, a => a.Archive(), ct);

    private static async Task<Results<Ok<SupplierBankAccountDto>, NotFound, Conflict<string>, ProblemHttpResult>> TransitionBankAccount(
        Guid id, string transition, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user,
        Action<SupplierBankAccount> action, CancellationToken ct)
    {
        var account = await db.SupplierBankAccounts.SingleOrDefaultAsync(a => a.Id == id, ct);
        if (account is null || !AdminTenant.Owns(user, account.TenantId))
        {
            return TypedResults.NotFound();
        }

        try
        {
            action(account);
        }
        catch (SupplierPayableRuleException ex)
        {
            return TypedResults.Conflict(ex.Message);
        }
        catch (FourEyesViolationException ex)
        {
            // A Denied audit entry: someone tried to approve their own payout account. Nothing else changed (the tracked
            // entity was not modified before the throw), so this save commits only the audit publish.
            await audit.RecordAsync(user.DeniedAttempt(
                account.TenantId, "SupplierBankAccount", account.Id.ToString(), $"payments.supplier_bank_account.{transition}",
                "four-eyes: the approver created or last edited this account"), ct);
            await db.SaveChangesAsync(ct);
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Another operator must approve",
                detail: ex.Message,
                extensions: new Dictionary<string, object?> { ["errorCode"] = FourEyesErrorCode });
        }

        await audit.RecordAsync(user.Mutation(
            account.TenantId, "SupplierBankAccount", account.Id.ToString(), $"payments.supplier_bank_account.{transition}", account.AccountName), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToDto(account));
    }

    private static async Task<Results<Ok<List<PayoutInstructionDto>>, ProblemHttpResult>> ListInstructions(
        Guid? tenantId, Guid? supplierEntityId, string? cursor, int? limit, ClaimsPrincipal user, PaymentsDbContext db,
        HttpResponse response, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var query = db.PayoutInstructions.AsNoTracking().Where(i => i.TenantId == tenant);
        if (supplierEntityId is not null)
        {
            query = query.Where(i => i.SupplierEntityId == supplierEntityId);
        }

        // Keyset-paged (audit E12, ADR-0097): newest first, ?cursor=&limit= (default and max 200), next cursor in X-Next-Cursor.
        var page = await query.PageAsync(i => i.CreatedAt, i => i.Id, descending: true, cursor, KeysetPaging.ClampLimit(limit, 200, 200), ct);
        KeysetPaging.WriteNextCursor(response, page.NextCursor);
        return TypedResults.Ok(page.Items.Select(ToDto).ToList());
    }

    private static async Task<Results<Created<PayoutInstructionDto>, NotFound, Conflict<string>, ProblemHttpResult>> CreateInstruction(
        CreatePayoutInstructionRequest request, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, request.TenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var bankAccount = await db.SupplierBankAccounts.SingleOrDefaultAsync(a =>
            a.Id == request.BankAccountId && a.TenantId == tenant && a.SupplierEntityId == request.SupplierEntityId, ct);
        if (bankAccount is null)
        {
            return TypedResults.NotFound();
        }

        if (!Enum.TryParse<PayoutCadence>(request.Cadence, ignoreCase: true, out var cadence))
        {
            return TypedResults.Conflict("Unsupported payout cadence.");
        }

        try
        {
            var existing = await db.PayoutInstructions
                .Where(i => i.TenantId == tenant && i.SupplierEntityId == request.SupplierEntityId && i.Active)
                .ToListAsync(ct);
            foreach (var instruction in existing)
            {
                instruction.Deactivate();
            }

            var created = PayoutInstruction.Create(bankAccount, cadence, DateTimeOffset.UtcNow);
            db.PayoutInstructions.Add(created);
            await audit.RecordAsync(user.Mutation(
                created.TenantId, "PayoutInstruction", created.Id.ToString(), "payments.payout_instruction.create", created.Cadence.ToString()), ct);
            await db.SaveChangesAsync(ct);
            return TypedResults.Created($"/admin/supplier-payouts/instructions/{created.Id}", ToDto(created));
        }
        catch (SupplierPayableRuleException ex)
        {
            return TypedResults.Conflict(ex.Message);
        }
    }

    // Modify an existing instruction's schedule (cadence) and/or the bank account it routes to. The
    // target bank account must be Active (same guard as create); the enum arrives numeric on the wire.
    private static async Task<Results<Ok<PayoutInstructionDto>, NotFound, Conflict<string>>> UpdateInstruction(
        Guid id, UpdatePayoutInstructionRequest request, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Cadence))
        {
            return TypedResults.Conflict("Unsupported payout cadence.");
        }

        var instruction = await db.PayoutInstructions.SingleOrDefaultAsync(i => i.Id == id, ct);
        if (instruction is null || !AdminTenant.Owns(user, instruction.TenantId))
        {
            return TypedResults.NotFound();
        }

        var bankAccountId = request.BankAccountId ?? instruction.BankAccountId;
        var bankAccount = await db.SupplierBankAccounts.SingleOrDefaultAsync(a =>
            a.Id == bankAccountId && a.TenantId == instruction.TenantId && a.SupplierEntityId == instruction.SupplierEntityId, ct);
        if (bankAccount is null)
        {
            return TypedResults.NotFound();
        }

        try
        {
            instruction.Update(bankAccount, request.Cadence);
        }
        catch (SupplierPayableRuleException ex)
        {
            return TypedResults.Conflict(ex.Message);
        }

        await audit.RecordAsync(user.Mutation(
            instruction.TenantId, "PayoutInstruction", instruction.Id.ToString(), "payments.payout_instruction.update", instruction.Cadence.ToString()), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToDto(instruction));
    }

    private static async Task<Results<Ok<PayoutInstructionDto>, NotFound>> DeactivateInstruction(
        Guid id, PaymentsDbContext db, IAuditRecorder audit, ClaimsPrincipal user, CancellationToken ct)
    {
        var instruction = await db.PayoutInstructions.SingleOrDefaultAsync(i => i.Id == id, ct);
        if (instruction is null || !AdminTenant.Owns(user, instruction.TenantId))
        {
            return TypedResults.NotFound();
        }

        instruction.Deactivate();
        await audit.RecordAsync(user.Mutation(
            instruction.TenantId, "PayoutInstruction", instruction.Id.ToString(), "payments.payout_instruction.deactivate"), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToDto(instruction));
    }

    private static SupplierBankAccountDto ToDto(SupplierBankAccount a) => new(
        a.Id, a.TenantId, a.SupplierEntityId, a.AccountName, a.BankCountry, a.RoutingNumberMasked,
        a.AccountNumberMasked, a.AccountTokenRef, a.State.ToString(), a.ApprovalReason, a.CreatedAt, a.ApprovedAt);

    private static PayoutInstructionDto ToDto(PayoutInstruction i) => new(
        i.Id, i.TenantId, i.SupplierEntityId, i.BankAccountId, i.Cadence.ToString(), i.Active, i.CreatedAt);
}

public record CreateSupplierBankAccountRequest(
    [property: Required] Guid TenantId,
    [property: Required] Guid SupplierEntityId,
    [property: Required] string AccountName,
    [property: Required, StringLength(2, MinimumLength = 2)] string BankCountry,
    [property: Required] string RoutingNumberMasked,
    [property: Required] string AccountNumberMasked,
    [property: Required] string AccountTokenRef);

public record UpdateSupplierBankAccountRequest(
    [property: Required] string AccountName,
    [property: Required, StringLength(2, MinimumLength = 2)] string BankCountry,
    [property: Required] string RoutingNumberMasked,
    [property: Required] string AccountNumberMasked,
    [property: Required] string AccountTokenRef);

public record PayoutDecisionRequest([property: Required] string Reason);

public record CreatePayoutInstructionRequest(
    [property: Required] Guid TenantId,
    [property: Required] Guid SupplierEntityId,
    [property: Required] Guid BankAccountId,
    [property: Required] string Cadence);

public record UpdatePayoutInstructionRequest(
    PayoutCadence Cadence,
    Guid? BankAccountId);

public record SupplierBankAccountDto(
    Guid Id, Guid TenantId, Guid SupplierEntityId, string AccountName, string BankCountry,
    string RoutingNumberMasked, string AccountNumberMasked, string AccountTokenRef, string State,
    string? ApprovalReason, DateTimeOffset CreatedAt, DateTimeOffset? ApprovedAt);

public record PayoutInstructionDto(
    Guid Id, Guid TenantId, Guid SupplierEntityId, Guid BankAccountId, string Cadence, bool Active, DateTimeOffset CreatedAt);
