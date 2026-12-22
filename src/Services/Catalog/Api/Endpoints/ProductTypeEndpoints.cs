using System.Security.Claims;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;

namespace ThreeCommerce.Catalog.Api.Endpoints;

/// <summary>
/// Admin management of the per-tenant product-type shipping policy (mt4_3): which
/// <see cref="ProductType"/> values require shipping / a carrier. Drives the publish-readiness
/// shipping-dimension gate. The ProductType set itself is a fixed vocabulary (the enum).
/// </summary>
public static class ProductTypeEndpoints
{
    public static IEndpointRouteBuilder MapProductTypes(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/product-types").WithTags("Admin Product Types")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/", List);
        group.MapPut("/", Update);
        return app;
    }

    // Audit D3 (ADR-0093): the caller's own tenant; a named other tenant only for platform staff.
    private static async Task<Results<Ok<List<ProductTypePolicyRow>>, ProblemHttpResult>> List(
        Guid? tenantId, ClaimsPrincipal user, ProductTypeShippingPolicyService svc, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var policy = await svc.GetOrDefaultAsync(tenant, ct);
        var rows = Enum.GetValues<ProductType>()
            .Select(t => new ProductTypePolicyRow(t.ToString(), (int)t, policy.RequiresShipping(t)))
            .ToList();
        return TypedResults.Ok(rows);
    }

    private static async Task<Results<Ok<List<ProductTypePolicyRow>>, BadRequest<string>, ProblemHttpResult>> Update(
        UpdateProductTypePolicyRequest request, ClaimsPrincipal user, ProductTypeShippingPolicyService svc, IPublishEndpoint publisher,
        IAuditRecorder audit, CancellationToken ct)
    {
        if (AdminTenant.Resolve(user, request.TenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var types = new List<ProductType>();
        foreach (var name in request.RequiresShippingTypes ?? [])
        {
            if (!Enum.TryParse<ProductType>(name, out var type))
            {
                return TypedResults.BadRequest($"Unknown product type '{name}'.");
            }

            types.Add(type);
        }

        var policy = await svc.SetAsync(tenant, types, publisher, ct,
            staged: (p, c) => audit.RecordAsync(user.Mutation(
                tenant, "ProductTypeShippingPolicy", p.Id.ToString(), "catalog.product_type_policy.update",
                $"requires shipping: [{string.Join(", ", types.Select(t => t.ToString()).OrderBy(t => t, StringComparer.Ordinal))}]"), c));
        var rows = Enum.GetValues<ProductType>()
            .Select(t => new ProductTypePolicyRow(t.ToString(), (int)t, policy.RequiresShipping(t)))
            .ToList();
        return TypedResults.Ok(rows);
    }
}

public sealed record ProductTypePolicyRow(string ProductType, int Value, bool RequiresShipping);

public sealed record UpdateProductTypePolicyRequest(Guid TenantId, string[]? RequiresShippingTypes);
