using System.Security.Cryptography;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure.Sessions;

namespace ThreeCommerce.Identity.Infrastructure;

/// <summary>
/// Operator user administration (aui_8): list users in a tenant, reset a user's password (issues a
/// one-time temporary password the operator passes on), and change a user's email (re-verification
/// required). Writes go through the tenant RLS scope (ADR-0024), like AuthService.
///
/// NOTE: gated by the admin role + an explicit tenantId today. True cross-tenant *global master* control
/// should additionally require MasterGlobal (platform scope) — tracked as a follow-up.
/// </summary>
public sealed class AdminUserService(IdentityDbContext db, IPasswordHasher passwordHasher, IAuditRecorder audit, IPublishEndpoint publisher, ISessionCache sessionCache)
{
    public async Task<List<AdminUserDto>> ListAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenantId), ct);
        var users = await db.Users.AsNoTracking()
            .Where(u => u.TenantId == tenantId)
            .OrderBy(u => u.Email)
            .Select(u => new AdminUserDto(u.Id, u.Email, u.Role, u.EmailVerified, u.FirstName, u.LastName, u.CreatedAt))
            .ToListAsync(ct);
        await scope.CommitAsync(ct);
        return users;
    }

    /// <summary>
    /// Sets a fresh temporary password and returns it (shown once to the operator). An operator reset is what you do
    /// to a compromised account (audit F-O), so in the same unit of work as the audit entry it also clears the lockout,
    /// revokes EVERY live session of the user and marks the account must-change-password: the temporary password signs
    /// in, but that session holds no claims until the user picks a new password (<c>PUT /password</c>).
    /// </summary>
    public async Task<string?> ResetPasswordAsync(Guid tenantId, Guid userId, Guid? actorId, string? actorRole, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenantId), ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        if (user is null)
        {
            return null;
        }

        var temporary = GenerateTemporaryPassword();
        user.PasswordHash = passwordHasher.Hash(temporary);
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        user.MustChangePassword = true;

        // Sessions are secret-keyed (not RLS'd): every live one of this user ends now, the attacker's included.
        var now = DateTimeOffset.UtcNow;
        await foreach (var session in db.Sessions
            .Where(s => s.UserId == user.Id && s.RevokedAt == null)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            session.RevokedAt = now;
        }

        // Records who reset whose password — never the password itself (mt6_2 PII-safety).
        await audit.RecordAsync(AuditCategories.Mutation(
            tenantId, actorId, actorRole, "User", userId.ToString(), "identity.user.reset_password"), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        // The revoked sessions must not be served from the introspection cache either (ADR-0044).
        await sessionCache.InvalidateUserAsync(userId, ct);
        return temporary;
    }

    /// <summary>
    /// Operator fallback (aui_8): manually marks a user's email verified when the shopper can't complete
    /// the emailed link. Publishes the SAME <see cref="EmailVerified"/> event the self-service flow does
    /// (<c>AuthService.VerifyEmailAsync</c>), so any prior guest orders for this email are attached to the
    /// account (FR-7). A raw DB flag flip skips that event and leaves order history out of sync — this
    /// path is the safe one. Idempotent: re-verifying re-publishes (harmless; the sweep only claims orders
    /// that are still unowned). Returns false only when the user isn't found in the tenant.
    /// </summary>
    public async Task<bool> VerifyEmailAsync(Guid tenantId, Guid userId, Guid? actorId, string? actorRole, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenantId), ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        if (user is null)
        {
            await scope.CommitAsync(ct);
            return false;
        }

        user.EmailVerified = true;
        // Enlisted in the EF outbox and flushed by SaveChangesAsync below — same ordering as AuthService.
        await publisher.Publish(new EmailVerified(user.Id, user.Email), ct);
        await audit.RecordAsync(AuditCategories.Mutation(
            tenantId, actorId, actorRole, "User", userId.ToString(), "identity.user.verify_email"), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Turns a user into a supplier-portal login bound to a supplier entity (sets the <see cref="Roles.Supplier"/>
    /// role + <see cref="User.SupplierEntityId"/>, and marks the email verified since an operator provisioned it).
    /// Bumps the principal's ClaimsVersion so any live sessions are invalidated and the new role/scope takes
    /// effect on the next login. Returns false only when the user isn't found in the tenant.
    /// </summary>
    public async Task<bool> MakeSupplierAsync(Guid tenantId, Guid userId, Guid supplierEntityId, Guid? actorId, string? actorRole, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenantId), ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        if (user is null)
        {
            await scope.CommitAsync(ct);
            return false;
        }

        user.Role = Roles.Supplier;
        user.SupplierEntityId = supplierEntityId;
        user.EmailVerified = true;

        // Invalidate live sessions: introspection matches Session.ClaimsVersion to the Principal's, so the
        // user must re-login to receive the supplier role + supplier_entity claim.
        if (user.PrincipalId is { } principalId)
        {
            var principal = await db.Principals.SingleOrDefaultAsync(p => p.Id == principalId, ct);
            if (principal is not null)
            {
                principal.ClaimsVersion++;
            }
        }

        await audit.RecordAsync(AuditCategories.Mutation(
            tenantId, actorId, actorRole, "User", userId.ToString(), "identity.user.make_supplier", supplierEntityId.ToString()), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        // The ClaimsVersion bump invalidated live sessions in Postgres; drop this user's cached
        // introspections too so the old role can't be served from cache (ADR-0044).
        await sessionCache.InvalidateUserAsync(userId, ct);
        return true;
    }

    /// <summary>Changes the user's email and marks it unverified (a fresh verification must follow).</summary>
    public async Task<bool> ChangeEmailAsync(Guid tenantId, Guid userId, string newEmail, Guid? actorId, string? actorRole, CancellationToken ct)
    {
        var normalized = newEmail.Trim().ToLowerInvariant();
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenantId), ct);
        if (await db.Users.AnyAsync(u => u.TenantId == tenantId && u.Email == normalized && u.Id != userId, ct))
        {
            await scope.CommitAsync(ct);
            return false; // email already in use in this tenant
        }

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        if (user is null)
        {
            await scope.CommitAsync(ct);
            return false;
        }

        var oldEmail = user.Email;
        var oldWasVerified = user.EmailVerified;
        user.Email = normalized;
        user.EmailVerified = false;
        if (oldWasVerified && !string.Equals(oldEmail, normalized, StringComparison.OrdinalIgnoreCase))
        {
            // Audit F-Q (ADR-0099): the records other services keep under the old address follow the person (same outbox
            // transaction as the change). The new address is unverified, so they stay hidden until it is verified (F-C).
            await publisher.Publish(new UserEmailChanged(tenantId, userId, oldEmail.Trim().ToLowerInvariant(), normalized), ct);
        }

        await audit.RecordAsync(AuditCategories.Mutation(
            tenantId, actorId, actorRole, "User", userId.ToString(), "identity.user.change_email"), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        return true;
    }

    private static string GenerateTemporaryPassword()
    {
        // 18 url-safe chars — strong, and readable enough to read out once.
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(18);
        return string.Concat(bytes.Select(b => alphabet[b % alphabet.Length]));
    }
}

public record AdminUserDto(Guid Id, string Email, string Role, bool EmailVerified, string? GivenName, string? FamilyName, DateTimeOffset CreatedAt);
