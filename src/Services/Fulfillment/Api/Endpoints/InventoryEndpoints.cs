using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.Fulfillment.Domain;
using ThreeCommerce.Fulfillment.Infrastructure;

namespace ThreeCommerce.Fulfillment.Api.Endpoints;

public static class InventoryEndpoints
{
    public static IEndpointRouteBuilder MapInventory(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/inventory").WithTags("Inventory")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy)
            .BindAdminTenant(); // audit D3 (ADR-0093): query/body tenantId bound to the acting tenant

        group.MapPost("/locations", CreateLocation);
        group.MapGet("/locations", ListLocations);
        // Stock feed — admins and supplier feeds set on-hand; dispatch/tracking stays admin-only (v1).
        group.MapPost("/stock", SetStock);
        group.MapGet("/stock", ListStock);
        // Manual restock of returned items (mt4_8) — operator-driven, partial allowed.
        group.MapPost("/restock", Restock);
        // Resync of Catalog's stock mirror from Fulfillment's rows (audit E8, ADR-0101).
        group.MapPost("/republish-availability", RepublishAvailability);
        return app;
    }

    /// <summary>The permission the availability resync needs (the PDP decides; PermissionRegistry has it on the ops role).</summary>
    public const string ManagePermission = "fulfillment.manage";

    private static async Task<Results<Ok<RepublishAvailabilityResponse>, ProblemHttpResult>> RepublishAvailability(
        Guid? tenantId, InventoryService inventory, PermissionGate permissions, FulfillmentDbContext db, IAuditRecorder audit,
        ClaimsPrincipal user, IConfiguration config, CancellationToken ct)
    {
        var tenant = tenantId ?? DefaultTenantId(config);
        if (await permissions.DenyUnlessAllowedAsync(
                user, ManagePermission, "InventoryAvailability", tenant.ToString(), "fulfillment.inventory.republish_availability",
                db, ct) is { } denied)
        {
            return denied;
        }

        var count = await inventory.RepublishAvailabilityAsync(tenant, ct, staged: (keys, c) => audit.RecordAsync(user.Mutation(
            tenant, "InventoryAvailability", tenant.ToString(), "fulfillment.inventory.republish_availability",
            $"republished availability for {keys} product/variant key(s)"), c));
        return TypedResults.Ok(new RepublishAvailabilityResponse(count));
    }

    private static async Task<Ok> Restock(
        RestockRequest request, ReservationService reservations, IAuditRecorder audit, ClaimsPrincipal user,
        IConfiguration config, CancellationToken ct)
    {
        var lines = request.Items
            .Select(i => new RestockLine(i.ProductId, i.VariantId, i.LocationId, i.Quantity))
            .ToList();
        var tenantId = request.TenantId ?? DefaultTenantId(config);
        await reservations.RestockAsync(tenantId, request.ReferenceId, lines, ct, staged: c => audit.RecordAsync(
            user.Mutation(tenantId, "InventoryRestock", request.ReferenceId.ToString(), "fulfillment.inventory.restock",
                $"{lines.Count} line(s), {lines.Sum(l => l.Quantity)} unit(s) returned to stock"), c));
        return TypedResults.Ok();
    }

    private static async Task<Results<Created<LocationDto>, BadRequest<string>>> CreateLocation(
        CreateLocationRequest request, InventoryService inventory, IAuditRecorder audit, ClaimsPrincipal user,
        IConfiguration config, CancellationToken ct)
    {
        try
        {
            var location = await inventory.CreateLocationAsync(
                request.TenantId ?? DefaultTenantId(config), request.EntityId, request.AddressId,
                request.Name, request.Kind, ct,
                staged: (l, c) => audit.RecordAsync(user.Mutation(
                    l.TenantId, "InventoryLocation", l.Id.ToString(), "fulfillment.inventory.location.create", l.Name), c));
            return TypedResults.Created($"/admin/inventory/locations/{location.Id}", ToDto(location));
        }
        catch (FulfillmentRuleException ex)
        {
            return TypedResults.BadRequest(ex.Message);
        }
    }

    private static async Task<Ok<List<LocationDto>>> ListLocations(
        Guid? tenantId, InventoryService inventory, IConfiguration config, CancellationToken ct)
    {
        var locations = await inventory.ListLocationsAsync(tenantId ?? DefaultTenantId(config), ct);
        return TypedResults.Ok(locations.Select(ToDto).ToList());
    }

    private static async Task<Results<Ok<StockDto>, BadRequest<string>>> SetStock(
        SetStockRequest request, InventoryService inventory, IAuditRecorder audit, ClaimsPrincipal user,
        IConfiguration config, CancellationToken ct)
    {
        try
        {
            var item = await inventory.SetStockAsync(
                request.TenantId ?? DefaultTenantId(config), request.LocationId, request.ProductId,
                request.VariantId, request.OnHand, ct,
                staged: (i, before, c) => audit.RecordAsync(user.Mutation(
                    i.TenantId, "InventoryItem", i.Id.ToString(), "fulfillment.inventory.set_stock",
                    $"product {i.ProductId} at location {i.LocationId}: on hand {before} -> {i.QuantityOnHand}"), c));
            return TypedResults.Ok(ToDto(item));
        }
        catch (FulfillmentRuleException ex)
        {
            return TypedResults.BadRequest(ex.Message);
        }
    }

    private static async Task<Ok<List<StockDto>>> ListStock(
        Guid? tenantId, Guid? productId, InventoryService inventory, IConfiguration config, CancellationToken ct)
    {
        var items = await inventory.ListStockAsync(tenantId ?? DefaultTenantId(config), productId, ct);
        return TypedResults.Ok(items.Select(ToDto).ToList());
    }

    private static Guid DefaultTenantId(IConfiguration config) =>
        Guid.TryParse(config["Tenancy:DefaultTenantId"], out var tenantId)
            ? tenantId
            : new Guid("00000000-0000-0000-0000-000000000001");

    private static LocationDto ToDto(InventoryLocation l) =>
        new(l.Id, l.TenantId, l.EntityId, l.AddressId, l.Name, l.Kind.ToString(), l.Status.ToString());

    private static StockDto ToDto(InventoryItem i) =>
        new(i.Id, i.LocationId, i.ProductId, i.VariantId, i.QuantityOnHand, i.QuantityReserved, i.Available);
}

public record CreateLocationRequest(
    Guid? TenantId,
    [property: Required] Guid EntityId,
    Guid? AddressId,
    [property: Required, MaxLength(200)] string Name,
    LocationKind Kind);

public record SetStockRequest(
    Guid? TenantId,
    [property: Required] Guid LocationId,
    [property: Required] Guid ProductId,
    Guid? VariantId,
    [property: Range(0, int.MaxValue)] int OnHand);

public record LocationDto(Guid Id, Guid TenantId, Guid EntityId, Guid? AddressId, string Name, string Kind, string Status);

public record StockDto(Guid Id, Guid LocationId, Guid ProductId, Guid? VariantId, int OnHand, int Reserved, int Available);

public record RepublishAvailabilityResponse(int Republished);

public record RestockRequest(Guid? TenantId, [property: Required] Guid ReferenceId, List<RestockItem> Items);

public record RestockItem(
    [property: Required] Guid ProductId, Guid? VariantId, [property: Required] Guid LocationId,
    [property: Range(1, int.MaxValue)] int Quantity);
