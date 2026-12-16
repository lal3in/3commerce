using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Auth;

/// <summary>
/// The tenant an admin request acts for (audit D1, ADR-0091). It comes from the caller's gateway-minted <c>tenant</c>
/// claim — never from a query or body <c>tenantId</c> on its own. A request MAY name a tenant (the Admin console's tenant
/// field, the CLI's <c>--tenant</c>), but that tenant is honoured only when <see cref="InternalClaimsAuth.CanActForTenant"/>
/// allows it: the caller's own tenant, or any tenant for platform staff (<see cref="InternalClaimsAuth.IsPlatformStaff"/>).
/// <list type="bullet">
/// <item>a named tenant the caller cannot act for → <c>403</c> problem+json, <c>errorCode: tenant_forbidden</c>;</item>
/// <item>no tenant claim at all → the same <c>403</c> (fail closed: nothing is resolved from configuration);</item>
/// <item>a resource loaded by id whose tenant the caller cannot act for → the endpoint answers <c>404</c> (not yours),
/// never <c>403</c>, so ids of another tenant's rows are not confirmed to exist.</item>
/// </list>
/// </summary>
public static class AdminTenant
{
    public const string ForbiddenErrorCode = "tenant_forbidden";

    /// <summary>The caller's own tenant (the gateway-minted <c>tenant</c> claim), or null when it carries none.</summary>
    public static Guid? Of(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) && tenant != Guid.Empty ? tenant : null;

    /// <summary>
    /// Resolves the tenant the request acts for into <paramref name="tenantId"/>: <paramref name="requested"/> when the caller
    /// may act for it, else the caller's own tenant. Null on success; otherwise the 403 problem to return.
    /// </summary>
    public static ProblemHttpResult? Resolve(ClaimsPrincipal user, Guid? requested, out Guid tenantId)
    {
        tenantId = Guid.Empty;
        if (requested is { } named && named != Guid.Empty)
        {
            if (!InternalClaimsAuth.CanActForTenant(user, named))
            {
                return Forbidden($"You cannot act for tenant {named}.");
            }

            tenantId = named;
            return null;
        }

        if (Of(user) is not { } own)
        {
            return Forbidden("The request carries no tenant.");
        }

        tenantId = own;
        return null;
    }

    /// <summary>Whether the caller may see or change a row of <paramref name="rowTenantId"/> (else: answer 404).</summary>
    public static bool Owns(ClaimsPrincipal user, Guid rowTenantId) => InternalClaimsAuth.CanActForTenant(user, rowTenantId);

    /// <summary>
    /// Binds every endpoint of an admin route group to the acting tenant (audit D3, ADR-0093) — the same rule as
    /// <see cref="Resolve"/>, applied declaratively to handlers that take the tenant as a <c>tenantId</c> parameter
    /// (query) or a <c>TenantId</c> property of their request body and pass it on as the tenant to act in:
    /// <list type="bullet">
    /// <item>a named tenant the caller cannot act for → <c>403 tenant_forbidden</c>, before the handler runs;</item>
    /// <item>no tenant named (null / <see cref="Guid.Empty"/>) → the argument is set to the caller's OWN tenant, so a
    /// handler's old "else the configured default tenant" fallback can no longer reach another tenant's data;</item>
    /// <item>a caller with no tenant claim → <c>403</c> (fail closed).</item>
    /// </list>
    /// Handlers that load a row by id must still check its tenant themselves (<see cref="Owns"/>) unless the service call
    /// they make is keyed by this (bound) tenant.
    /// </summary>
    public static TBuilder BindAdminTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilterFactory(BindingFilter);

    private static EndpointFilterDelegate BindingFilter(EndpointFilterFactoryContext context, EndpointFilterDelegate next)
    {
        var bindings = new List<(int Index, PropertyInfo? Property)>();
        var parameters = context.MethodInfo.GetParameters();
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (IsTenantType(parameter.ParameterType)
                && string.Equals(parameter.Name, "tenantId", StringComparison.OrdinalIgnoreCase))
            {
                bindings.Add((i, null));
            }
            else if (IsRequestType(parameter.ParameterType)
                     && parameter.ParameterType.GetProperty("TenantId", BindingFlags.Public | BindingFlags.Instance) is
                         { CanRead: true, CanWrite: true } property
                     && IsTenantType(property.PropertyType))
            {
                bindings.Add((i, property));
            }
        }

        if (bindings.Count == 0)
        {
            return next;
        }

        return async invocation =>
        {
            var user = invocation.HttpContext.User;
            foreach (var (index, property) in bindings)
            {
                var argument = invocation.Arguments[index];
                if (property is not null && argument is null)
                {
                    continue; // an optional body that was not sent names no tenant
                }

                var named = (property is null ? argument : property.GetValue(argument)) as Guid?;
                if (named is { } tenant && tenant != Guid.Empty)
                {
                    if (!InternalClaimsAuth.CanActForTenant(user, tenant))
                    {
                        return Forbidden($"You cannot act for tenant {tenant}.");
                    }

                    continue;
                }

                if (Of(user) is not { } own)
                {
                    return Forbidden("The request carries no tenant.");
                }

                if (property is null)
                {
                    invocation.Arguments[index] = own;
                }
                else
                {
                    property.SetValue(argument, own);
                }
            }

            return await next(invocation);
        };
    }

    private static bool IsTenantType(Type type) => type == typeof(Guid) || type == typeof(Guid?);

    // A request DTO (the JSON body): an app-defined class/record, never a framework or DI service type.
    private static bool IsRequestType(Type type) =>
        type.IsClass && type != typeof(string)
        && type.Namespace is { } ns && !ns.StartsWith("System", StringComparison.Ordinal)
        && !ns.StartsWith("Microsoft", StringComparison.Ordinal);

    /// <summary>The <c>403 tenant_forbidden</c> problem.</summary>
    public static ProblemHttpResult Forbidden(string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "Tenant not allowed",
            detail: detail,
            extensions: new Dictionary<string, object?> { ["errorCode"] = ForbiddenErrorCode });
}
