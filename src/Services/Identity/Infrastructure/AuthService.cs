using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Domain.Tenancy;
using ThreeCommerce.Identity.Infrastructure.Security;
using ThreeCommerce.Identity.Infrastructure.Sessions;

namespace ThreeCommerce.Identity.Infrastructure;

/// <summary>
/// Custom auth flows on vetted primitives (ADR-0012). Events (verification/reset
/// emails) publish through the EF outbox in the same transaction as the state change.
/// </summary>
public sealed class AuthService(
    IdentityDbContext db,
    IPasswordHasher passwordHasher,
    IPublishEndpoint publisher,
    TimeProvider time,
    IdentityBootstrapper bootstrapper,
    MfaPlatformPolicy platformMfa,
    ISessionCache sessionCache,
    TotpSecretProtector totpSecrets,
    ILogger<AuthService> logger) : IAuthService
{
    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(14);
    private static readonly TimeSpan VerifyTokenLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan ResetTokenLifetime = TimeSpan.FromHours(1);
    private const int LockoutThreshold = 5;
    private static readonly TimeSpan MaxLockout = TimeSpan.FromMinutes(15);

    public async Task<RegisterResult> RegisterAsync(string email, string password, MemberProfile? profile, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(ct);
        // Tenant-scoped RLS context for the Users write (ADR-0024). Tenants/Roles/Permissions are
        // not RLS'd, so the seeding below is unaffected by the scope.
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenant.Id), ct);
        await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, ct);

        var existing = await db.Users.SingleOrDefaultAsync(u => u.TenantId == tenant.Id && u.Email == normalized, ct);
        if (existing is not null)
        {
            // No enumeration: same outcome shape; no email sent (silent no-op).
            logger.LogInformation("Registration attempt for existing email (suppressed)");
            return new RegisterResult(IsNewUser: false);
        }

        var now = time.GetUtcNow();
        var principal = new Principal
        {
            Id = Guid.CreateVersion7(),
            Type = PrincipalType.Human,
            DisplayName = normalized,
            CreatedAt = now,
        };
        db.Principals.Add(principal);

        var user = new User
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PrincipalId = principal.Id,
            Email = normalized,
            PasswordHash = passwordHasher.Hash(password),
            Title = Trim(profile?.Title),
            FirstName = Trim(profile?.FirstName),
            MiddleName = Trim(profile?.MiddleName),
            LastName = Trim(profile?.LastName),
            PreferredName = Trim(profile?.PreferredName),
            Phone = Trim(profile?.Phone),
            DateOfBirth = profile?.DateOfBirth,
            MarketingConsent = profile?.MarketingConsent ?? false,
            CreatedAt = now,
        };
        db.Users.Add(user);

        var membership = await bootstrapper.EnsureMembershipAsync(tenant.Id, principal, MembershipKind.Customer, isTenantOwner: false, ct);
        await bootstrapper.AssignRoleAsync(membership, Roles.Customer, ct);

        var rawToken = CreateEmailToken(user.Id, EmailTokenPurpose.VerifyEmail, VerifyTokenLifetime, now);
        await publisher.Publish(new UserRegistered(user.Id, user.Email, rawToken), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);

        return new RegisterResult(IsNewUser: true);
    }

    public async Task<LoginResult?> LoginAsync(string email, string password, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var now = time.GetUtcNow();
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(ct);
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenant.Id), ct);
        await bootstrapper.SeedPermissionRegistryAsync(tenant.Id, ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == tenant.Id && u.Email == normalized, ct);

        if (user is null)
        {
            // Burn comparable time so missing-vs-wrong-password is not distinguishable.
            passwordHasher.Verify(password, passwordHasher.Hash("timing-equalizer"));
            logger.LoginUnknownAccount(tenant.Id);
            return null;
        }

        if (user.LockoutUntil is { } until && until > now)
        {
            logger.LoginRefusedLockedOut(user.Id, user.TenantId, until);
            return null;
        }

        if (!passwordHasher.Verify(password, user.PasswordHash))
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= LockoutThreshold)
            {
                var minutes = Math.Min(
                    Math.Pow(2, user.FailedLoginCount - LockoutThreshold),
                    MaxLockout.TotalMinutes);
                user.LockoutUntil = now.AddMinutes(minutes);
                logger.AccountLockedOut(user.Id, user.TenantId, user.FailedLoginCount, user.LockoutUntil.Value, "password");
            }
            else
            {
                logger.LoginWrongPassword(user.Id, user.TenantId, user.FailedLoginCount);
            }

            await db.SaveChangesAsync(ct);
            await scope.CommitAsync(ct);
            return null;
        }

        user.FailedLoginCount = 0;
        user.LockoutUntil = null;

        var principal = await bootstrapper.EnsureHumanPrincipalForUserAsync(user, ct);
        var membership = await bootstrapper.EnsureMembershipAsync(
            tenant.Id,
            principal,
            user.Role == Roles.Admin ? MembershipKind.Staff : MembershipKind.Customer,
            isTenantOwner: user.Role == Roles.Admin,
            ct);
        await bootstrapper.AssignRoleAsync(membership, user.Role, ct);

        // A confirmed factor is ALWAYS challenged (voluntary enrollment included); the policy only
        // governs whether unenrolled users are told to enroll (mt6_10 GOTCHA: required-but-unenrolled
        // logs in with a nag, never a block — the bootstrap admin must not be lockable-out before
        // a factor exists).
        var mfaPending = await db.MfaEnrollments.AnyAsync(e => e.UserId == user.Id && e.ConfirmedAt != null, ct);

        var rawToken = OpaqueToken.Generate();
        var session = new Session
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            ClaimsVersion = principal.ClaimsVersion,
            TokenHash = OpaqueToken.HashOf(rawToken),
            CreatedAt = now,
            ExpiresAt = now + SessionLifetime,
            MfaPending = mfaPending,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);

        logger.LoginSucceeded(user.Id, user.TenantId, mfaPending);
        if (user.MustChangePassword)
        {
            logger.LoginPasswordChangeRequired(user.Id, user.TenantId);
        }

        return new LoginResult(rawToken, user.Id, user.Role, session.ExpiresAt, mfaPending, user.MustChangePassword);
    }

    public async Task LogoutAsync(string rawSessionToken, CancellationToken ct)
    {
        var hash = OpaqueToken.HashOf(rawSessionToken);
        var session = await db.Sessions.SingleOrDefaultAsync(s => s.TokenHash == hash, ct);
        if (session is not null && session.RevokedAt is null)
        {
            session.RevokedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            await sessionCache.InvalidateTokenAsync(hash, session.UserId, ct);
        }
    }

    public async Task<bool> VerifyEmailAsync(string rawToken, CancellationToken ct)
    {
        // Secret-keyed, cross-tenant: the token resolves the user. Platform scope so the Users
        // RLS policy permits loading the user regardless of tenant (ADR-0024/0025).
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var token = await FindUsableTokenAsync(rawToken, EmailTokenPurpose.VerifyEmail, ct);
        if (token is null)
        {
            return false;
        }

        token.UsedAt = time.GetUtcNow();
        var user = await db.Users.SingleAsync(u => u.Id == token.UserId, ct);
        user.EmailVerified = true;
        // Attach any prior guest orders placed with this (now-verified) email (FR-7).
        await publisher.Publish(new EmailVerified(user.Id, user.Email), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        return true;
    }

    public async Task RequestPasswordResetAsync(string email, CancellationToken ct)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var tenant = await bootstrapper.EnsureDefaultTenantAsync(ct);
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.ForTenant(tenant.Id), ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == tenant.Id && u.Email == normalized, ct);
        if (user is null)
        {
            return; // no enumeration
        }

        var now = time.GetUtcNow();
        var rawToken = CreateEmailToken(user.Id, EmailTokenPurpose.ResetPassword, ResetTokenLifetime, now);
        await publisher.Publish(new PasswordResetRequested(user.Id, user.Email, rawToken), ct);
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
    }

    public async Task<bool> ConfirmPasswordResetAsync(string rawToken, string newPassword, CancellationToken ct)
    {
        // Secret-keyed, cross-tenant (token resolves the user) — platform scope.
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var token = await FindUsableTokenAsync(rawToken, EmailTokenPurpose.ResetPassword, ct);
        if (token is null)
        {
            return false;
        }

        var now = time.GetUtcNow();
        token.UsedAt = now;

        var user = await db.Users.SingleAsync(u => u.Id == token.UserId, ct);
        user.PasswordHash = passwordHasher.Hash(newPassword);
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;

        // Credential change revokes every live session (NFR-8 hygiene).
        await foreach (var session in db.Sessions
            .Where(s => s.UserId == user.Id && s.RevokedAt == null)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            session.RevokedAt = now;
        }

        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        // Credential reset revoked every session — drop all of this user's cached introspections too.
        await sessionCache.InvalidateUserAsync(user.Id, ct);
        return true;
    }

    public async Task<SessionInfo?> IntrospectAsync(string rawSessionToken, CancellationToken ct)
    {
        var hash = OpaqueToken.HashOf(rawSessionToken);
        var now = time.GetUtcNow();

        // Cache-aside (ADR-0044): the gateway introspects every request, so serve a cached result when we
        // have one. Only fully-authenticated, non-MFA-pending sessions are ever cached (below), and the
        // cache is invalidated on logout / reset / ClaimsVersion bump, so a cache hit is safe.
        var cached = await sessionCache.GetAsync(hash, ct);
        if (cached is not null)
        {
            return cached;
        }

        // The session token is global; resolving its user is inherently cross-tenant (the gateway
        // calls this before any tenant scope of its own), so introspection reads under platform
        // scope and the Users RLS policy permits the join (ADR-0024).
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var row = await db.Sessions
            // MFA-pending sessions hold no claims anywhere on the platform (mt6_10) — the challenge
            // endpoint resolves the raw cookie itself, exactly like Logout.
            .Where(s => s.TokenHash == hash && s.RevokedAt == null && s.ExpiresAt > now && !s.MfaPending)
            .Join(db.Users, s => s.UserId, u => u.Id, (s, u) => new { Session = s, User = u })
            .Join(db.Principals, x => x.User.PrincipalId, p => p.Id, (x, p) => new { x.Session, x.User, Principal = p })
            .Where(x => x.Session.ClaimsVersion == x.Principal.ClaimsVersion && x.Principal.Status == PrincipalStatus.Active)
            // An operator-reset password must be replaced first (audit F-O): until then the session holds no claims.
            .Where(x => x.User.TenantId != null && !x.User.MustChangePassword)
            .Select(x => new
            {
                x.Session,
                x.User,
                x.Principal.IsPlatformAdmin,
                // The step-up posture (ADR-0085): a confirmed factor, else whether the effective MFA policy demands one.
                Enrolled = db.MfaEnrollments.Any(e => e.UserId == x.User.Id && e.ConfirmedAt != null),
                TenantPolicy = db.Tenants.Where(t => t.Id == x.User.TenantId).Select(t => (MfaRequirement?)t.MfaPolicy).FirstOrDefault(),
            })
            .SingleOrDefaultAsync(ct);

        await scope.CommitAsync(ct);
        var result = row is null
            ? null
            : new SessionInfo(
                row.Session.Id, row.User.Id, row.User.TenantId!.Value, row.User.Role, row.User.Email, row.Session.ExpiresAt,
                row.Session.StrongAuthAt, row.Session.StrongAuthAt != null ? "pwd otp" : "pwd", row.User.EmailVerified,
                row.User.SupplierEntityId,
                MfaPostures.Of(row.Enrolled, new MfaPolicy(platformMfa.Minimum, row.TenantPolicy ?? MfaRequirement.Disabled)
                    .RequiresMfa(row.User.Role == Roles.Admin)),
                row.IsPlatformAdmin);
        if (result is not null)
        {
            await sessionCache.SetAsync(hash, result, ct);
        }

        return result;
    }

    public async Task<MfaStatus?> GetMfaStatusAsync(string rawSessionToken, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var resolved = await ResolveSessionAsync(rawSessionToken, includePending: true, ct, includePasswordChange: true);
        if (resolved is null)
        {
            return null;
        }

        var (session, user) = resolved.Value;

        var enrolled = await db.MfaEnrollments.AnyAsync(e => e.UserId == user.Id && e.ConfirmedAt != null, ct);
        var tenantPolicy = user.TenantId is { } tenantId
            ? await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.MfaPolicy).SingleAsync(ct)
            : MfaRequirement.Disabled;
        var required = new MfaPolicy(platformMfa.Minimum, tenantPolicy).RequiresMfa(user.Role == Roles.Admin);
        await scope.CommitAsync(ct);
        return new MfaStatus(enrolled, session.MfaPending, required);
    }

    public async Task<MfaEnrollmentStart?> BeginMfaEnrollmentAsync(string rawSessionToken, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var resolved = await ResolveSessionAsync(rawSessionToken, includePending: false, ct);
        if (resolved is null)
        {
            return null;
        }

        var user = resolved.Value.User;

        var enrollment = await db.MfaEnrollments.SingleOrDefaultAsync(e => e.UserId == user.Id, ct);
        if (enrollment?.IsConfirmed == true)
        {
            // Resetting a confirmed factor from a mere session would be an account-takeover lever;
            // that path is a deliberate support/recovery flow, not this endpoint.
            return null;
        }

        var secret = Totp.GenerateSecret();
        if (enrollment is null)
        {
            db.MfaEnrollments.Add(new MfaEnrollment
            {
                Id = Guid.CreateVersion7(),
                UserId = user.Id,
                ProtectedSecret = totpSecrets.Protect(secret, user.Id), // encrypted at rest (ADR-0085)
                CreatedAt = time.GetUtcNow(),
            });
        }
        else
        {
            enrollment.ProtectedSecret = totpSecrets.Protect(secret, user.Id);
            enrollment.LastUsedTimeStep = null;
        }

        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        return new MfaEnrollmentStart(secret, Totp.OtpauthUri("3commerce", user.Email, secret));
    }

    public async Task<IReadOnlyList<string>?> ConfirmMfaEnrollmentAsync(string rawSessionToken, string code, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var resolved = await ResolveSessionAsync(rawSessionToken, includePending: false, ct);
        var now = time.GetUtcNow();
        if (resolved is null)
        {
            return null;
        }

        var (session, user) = resolved.Value;

        var enrollment = await db.MfaEnrollments.SingleOrDefaultAsync(e => e.UserId == user.Id && e.ConfirmedAt == null, ct);
        if (enrollment is null || await CheckTotpAsync(enrollment, user, code, now, ct) != TotpCheck.Accepted)
        {
            logger.MfaEnrollmentConfirmFailed(user.Id, user.TenantId);
            return null;
        }

        var recoveryCodes = Enumerable.Range(0, 8)
            .Select(_ => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(5)))
            .ToList();
        enrollment.ConfirmedAt = now;
        enrollment.RecoveryCodeHashes = recoveryCodes.Select(OpaqueToken.HashOf).ToList();
        session.StrongAuthAt = now; // possession just proven
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        // Every session of this user changes MFA posture (none/required → enrolled): drop the cached introspections.
        await sessionCache.InvalidateUserAsync(user.Id, ct);
        return recoveryCodes;
    }

    public async Task<bool> CompleteMfaChallengeAsync(string rawSessionToken, string code, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var resolved = await ResolveSessionAsync(rawSessionToken, includePending: true, ct, includePasswordChange: true);
        var now = time.GetUtcNow();
        if (resolved is null || !resolved.Value.Session.MfaPending)
        {
            return false;
        }

        var (session, user) = resolved.Value;

        // Wrong codes feed the same counter/lockout as wrong passwords — a pending session is
        // not an unthrottled TOTP oracle.
        if (user.LockoutUntil is { } until && until > now)
        {
            logger.MfaChallengeRefusedLockedOut(user.Id, user.TenantId, until);
            return false;
        }

        var enrollment = await db.MfaEnrollments.SingleOrDefaultAsync(e => e.UserId == user.Id && e.ConfirmedAt != null, ct);
        if (enrollment is null)
        {
            return false;
        }

        var codeHash = OpaqueToken.HashOf(code);
        var isRecovery = enrollment.RecoveryCodeHashes.Contains(codeHash);
        if (!isRecovery && await CheckTotpAsync(enrollment, user, code, now, ct) != TotpCheck.Accepted)
        {
            if (CountFailedFactor(user, now, "mfa"))
            {
                logger.MfaChallengeFailed(user.Id, user.TenantId, user.FailedLoginCount);
            }

            await db.SaveChangesAsync(ct);
            await scope.CommitAsync(ct);
            return false;
        }

        if (isRecovery)
        {
            enrollment.RecoveryCodeHashes.Remove(codeHash); // one-time use
        }

        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        session.MfaPending = false;
        session.StrongAuthAt = now;
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        return true;
    }

    public async Task<bool> StepUpAsync(string rawSessionToken, string code, CancellationToken ct)
    {
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var resolved = await ResolveSessionAsync(rawSessionToken, includePending: false, ct);
        var now = time.GetUtcNow();
        if (resolved is null)
        {
            return false;
        }

        var (session, user) = resolved.Value;

        // Wrong step-up codes feed the same counter/lockout as the login challenge (audit B6): a stolen session is not
        // an unthrottled TOTP oracle. Recovery codes are a sign-in fallback only — never a step-up.
        if (user.LockoutUntil is { } until && until > now)
        {
            logger.MfaStepUpRefusedLockedOut(user.Id, user.TenantId, until);
            return false;
        }

        var enrollment = await db.MfaEnrollments.SingleOrDefaultAsync(e => e.UserId == user.Id && e.ConfirmedAt != null, ct);
        if (enrollment is null)
        {
            logger.MfaStepUpFailed(user.Id, user.TenantId);
            return false;
        }

        if (await CheckTotpAsync(enrollment, user, code, now, ct) != TotpCheck.Accepted)
        {
            if (CountFailedFactor(user, now, "step-up"))
            {
                logger.MfaStepUpFailed(user.Id, user.TenantId);
            }

            await db.SaveChangesAsync(ct);
            await scope.CommitAsync(ct);
            return false;
        }

        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        session.StrongAuthAt = now;
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        // The cached introspection carries the OLD auth_time: drop it so the retried action sees the fresh one.
        await sessionCache.InvalidateTokenAsync(session.TokenHash, user.Id, ct);
        return true;
    }

    private enum TotpCheck
    {
        Accepted = 0,
        Wrong = 1,
        Replayed = 2,
    }

    /// <summary>
    /// Verifies a TOTP code against the (decrypted) factor and consumes its time step: a code of the last accepted step
    /// or an earlier one is <see cref="TotpCheck.Replayed"/> (audit B6). The step is claimed with ONE conditional UPDATE,
    /// so two concurrent requests with the same code can't both pass. A legacy plaintext / old-key secret is re-sealed.
    /// </summary>
    private async Task<TotpCheck> CheckTotpAsync(MfaEnrollment enrollment, User user, string code, DateTimeOffset now, CancellationToken ct)
    {
        if (totpSecrets.Unprotect(enrollment.ProtectedSecret, enrollment.UserId) is not { } secret
            || Totp.VerifyStep(secret, code, now) is not { } step)
        {
            return TotpCheck.Wrong;
        }

        var claimed = await db.MfaEnrollments
            .Where(e => e.Id == enrollment.Id && (e.LastUsedTimeStep == null || e.LastUsedTimeStep < step))
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.LastUsedTimeStep, step), ct);
        if (claimed == 0)
        {
            logger.MfaCodeReplayed(user.Id, user.TenantId);
            return TotpCheck.Replayed;
        }

        if (totpSecrets.NeedsReseal(enrollment.ProtectedSecret))
        {
            enrollment.ProtectedSecret = totpSecrets.Protect(secret, enrollment.UserId);
        }

        return TotpCheck.Accepted;
    }

    /// <summary>Counts a failed second factor toward the login lockout; false when it just locked the account (logged).</summary>
    private bool CountFailedFactor(User user, DateTimeOffset now, string factor)
    {
        user.FailedLoginCount++;
        if (user.FailedLoginCount < LockoutThreshold)
        {
            return true;
        }

        var minutes = Math.Min(Math.Pow(2, user.FailedLoginCount - LockoutThreshold), MaxLockout.TotalMinutes);
        user.LockoutUntil = now.AddMinutes(minutes);
        logger.AccountLockedOut(user.Id, user.TenantId, user.FailedLoginCount, user.LockoutUntil.Value, factor);
        return false;
    }

    public async Task<PasswordChangeResult> ChangePasswordAsync(
        string rawSessionToken, string currentPassword, string newPassword, CancellationToken ct)
    {
        // Token-keyed like Logout / the MFA challenge: platform scope resolves the session's user across tenants.
        await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
        var resolved = await ResolveSessionAsync(rawSessionToken, includePending: false, ct, includePasswordChange: true);
        if (resolved is null)
        {
            return PasswordChangeResult.NoSession;
        }

        var (session, user) = resolved.Value;
        var now = time.GetUtcNow();
        if (user.LockoutUntil is { } until && until > now)
        {
            logger.PasswordChangeFailed(user.Id, user.TenantId, user.FailedLoginCount);
            return PasswordChangeResult.WrongPassword;
        }

        // The current password is re-proven, and a wrong one feeds the login lockout: a stolen session is not a
        // password oracle.
        if (!passwordHasher.Verify(currentPassword, user.PasswordHash))
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= LockoutThreshold)
            {
                var minutes = Math.Min(Math.Pow(2, user.FailedLoginCount - LockoutThreshold), MaxLockout.TotalMinutes);
                user.LockoutUntil = now.AddMinutes(minutes);
                logger.AccountLockedOut(user.Id, user.TenantId, user.FailedLoginCount, user.LockoutUntil.Value, "password-change");
            }
            else
            {
                logger.PasswordChangeFailed(user.Id, user.TenantId, user.FailedLoginCount);
            }

            await db.SaveChangesAsync(ct);
            await scope.CommitAsync(ct);
            return PasswordChangeResult.WrongPassword;
        }

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            return PasswordChangeResult.SamePassword;
        }

        user.PasswordHash = passwordHasher.Hash(newPassword);
        user.MustChangePassword = false;
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;

        // A credential change ends every OTHER session (NFR-8, like the emailed reset); this one carries on.
        await foreach (var other in db.Sessions
            .Where(s => s.UserId == user.Id && s.RevokedAt == null && s.Id != session.Id)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            other.RevokedAt = now;
        }

        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        await sessionCache.InvalidateUserAsync(user.Id, ct);
        logger.PasswordChanged(user.Id, user.TenantId);
        return PasswordChangeResult.Changed;
    }

    /// <summary>
    /// Live session + user by raw token; <paramref name="includePending"/> admits MFA-pending sessions,
    /// <paramref name="includePasswordChange"/> sessions of a user who must change an operator-reset password first
    /// (audit F-O) — only the MFA status/challenge and the password change itself admit those.
    /// </summary>
    private async Task<(Session Session, User User)?> ResolveSessionAsync(
        string rawSessionToken, bool includePending, CancellationToken ct, bool includePasswordChange = false)
    {
        var hash = OpaqueToken.HashOf(rawSessionToken);
        var now = time.GetUtcNow();
        var session = await db.Sessions.SingleOrDefaultAsync(
            s => s.TokenHash == hash && s.RevokedAt == null && s.ExpiresAt > now, ct);
        if (session is null || (session.MfaPending && !includePending))
        {
            return null;
        }

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == session.UserId, ct);
        return user is null || (user.MustChangePassword && !includePasswordChange) ? null : (session, user);
    }

    private string CreateEmailToken(Guid userId, EmailTokenPurpose purpose, TimeSpan lifetime, DateTimeOffset now)
    {
        var raw = OpaqueToken.Generate();
        db.EmailTokens.Add(new EmailToken
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            TokenHash = OpaqueToken.HashOf(raw),
            Purpose = purpose,
            ExpiresAt = now + lifetime,
        });
        return raw;
    }

    private async Task<EmailToken?> FindUsableTokenAsync(string rawToken, EmailTokenPurpose purpose, CancellationToken ct)
    {
        var hash = OpaqueToken.HashOf(rawToken);
        var now = time.GetUtcNow();
        return await db.EmailTokens.SingleOrDefaultAsync(
            t => t.TokenHash == hash && t.Purpose == purpose && t.UsedAt == null && t.ExpiresAt > now, ct);
    }
}
