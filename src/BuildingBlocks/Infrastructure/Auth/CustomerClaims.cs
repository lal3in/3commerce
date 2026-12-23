using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Auth;

/// <summary>
/// Reads the signed-in customer's identity from the internal-claims principal for "/me" surfaces
/// (Phase 7 / mt7_6). The gateway mints `tenant` + `email` claims from the introspected session, so a
/// service scopes customer-owned data to these — never to a client-supplied parameter.
/// </summary>
public static class CustomerClaims
{
    public static bool TryRead(ClaimsPrincipal user, out Guid tenantId, out string email)
    {
        tenantId = Guid.Empty;
        email = string.Empty;

        var claimedEmail = user.FindFirstValue("email");
        if (string.IsNullOrWhiteSpace(claimedEmail) || !Guid.TryParse(user.FindFirstValue("tenant"), out var claimedTenant))
        {
            return false;
        }

        tenantId = claimedTenant;
        email = claimedEmail;
        return true;
    }

    public const string EmailUnverifiedErrorCode = "email_unverified";

    /// <summary>Whether the gateway stamped <c>email_verified=true</c> (it mints it from the introspected user).</summary>
    public static bool IsEmailVerified(ClaimsPrincipal user) =>
        string.Equals(user.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Email-keyed customer surfaces (entitlements, usage, usage charges, subscriptions) require a VERIFIED email (audit F-C,
    /// ADR-0099): anyone can register an address they do not own, and these records are keyed by that address alone.
    /// A caller without a verified email gets <c>403 email_unverified</c>; an anonymous one still gets 401 from the policy.
    /// </summary>
    public static TBuilder RequireVerifiedEmail<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            if (context.HttpContext.User.Identity?.IsAuthenticated == true && !IsEmailVerified(context.HttpContext.User))
            {
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Email not verified",
                    detail: "Verify your email address to use this.",
                    extensions: new Dictionary<string, object?> { ["errorCode"] = EmailUnverifiedErrorCode });
            }

            return await next(context);
        });
}
