using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;

namespace ThreeCommerce.Identity.Infrastructure.Security;

/// <summary>
/// The data half of the TOTP-secret encryption migration (ADR-0085): the schema migration
/// (<c>MfaSecretEncryptionAndReplay</c>) only renames the column, because the key lives in Identity's configuration,
/// not in the migrator. At every Identity start this pass seals each row still holding a plaintext Base32 secret — or an
/// envelope of a previous key after a rotation — with the current <c>Mfa:SecretKey</c>. Idempotent; batches of 500; a row
/// it can't open is left for an operator (counted, never thrown). Verification also re-seals a row on use.
/// </summary>
public static class MfaSecretSealer
{
    private const int BatchSize = 500;

    /// <summary>Seals every pending row; returns how many it re-sealed.</summary>
    public static async Task<int> SealAsync(IdentityDbContext db, TotpSecretProtector protector, ILogger logger, CancellationToken ct)
    {
        var sealedCount = 0;
        var current = protector.CurrentPrefix;

        // MfaEnrollments carry no TenantId (isolation is transitive via Users): platform scope, like introspection.
        List<Guid> pending;
        await using (var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct))
        {
            pending = await db.MfaEnrollments.Where(e => !e.ProtectedSecret.StartsWith(current)).Select(e => e.Id).ToListAsync(ct);
            await scope.CommitAsync(ct);
        }

        foreach (var chunk in pending.Chunk(BatchSize))
        {
            await using var scope = await db.BeginTenantScopeAsync(TenantContext.Platform(), ct);
            var batch = await db.MfaEnrollments.Where(e => chunk.Contains(e.Id)).ToListAsync(ct);
            foreach (var enrollment in batch)
            {
                if (protector.NeedsReseal(enrollment.ProtectedSecret)
                    && protector.Unprotect(enrollment.ProtectedSecret, enrollment.UserId) is { } secret)
                {
                    enrollment.ProtectedSecret = protector.Protect(secret, enrollment.UserId);
                    sealedCount++;
                }
            }

            await db.SaveChangesAsync(ct);
            await scope.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }

        if (sealedCount > 0)
        {
            logger.MfaSecretsSealed(sealedCount);
        }

        return sealedCount;
    }
}
