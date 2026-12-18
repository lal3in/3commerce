using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Fulfillment.Domain;
using ThreeCommerce.Fulfillment.Domain.Carriers;
using ThreeCommerce.Fulfillment.Infrastructure.Carriers;

namespace ThreeCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Packages, labels, and tracking for a shipment (mt4_7). Automation is off by default — operators
/// add packages and buy labels / refresh tracking through these calls (manual fallback). Labels and
/// tracking go through the carrier seam (mt4_4); only the Fake provides them today, so it is the
/// fallback for real carriers until their label/tracking adapters land.
/// </summary>
public sealed class ShipmentService(
    FulfillmentDbContext db, TimeProvider clock, CarrierRegistry registry, FakeCarrierProvider fake, IPublishEndpoint publisher)
{
    private static readonly ShipAddress Placeholder = new("", "", "", "", "");

    public async Task<Package?> AddPackageAsync(Guid tenantId, Guid shipmentId, Parcel parcel, CancellationToken ct,
        Func<Package, CancellationToken, Task>? staged = null)
    {
        var exists = await db.Shipments.AnyAsync(s => s.Id == shipmentId && s.TenantId == tenantId, ct);
        if (!exists)
        {
            return null;
        }

        var package = Package.Create(shipmentId, tenantId, parcel, clock.GetUtcNow());
        db.Packages.Add(package);
        if (staged is not null)
        {
            await staged(package, ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        return package;
    }

    public async Task<Package?> BuyLabelAsync(Guid tenantId, Guid packageId, CarrierCode? carrier, CancellationToken ct,
        Func<Package, CancellationToken, Task>? staged = null)
    {
        var package = await db.Packages.FirstOrDefaultAsync(p => p.Id == packageId && p.TenantId == tenantId, ct);
        if (package is null)
        {
            return null;
        }

        ICarrierLabelProvider provider = (carrier is { } code ? registry.Labels(code) : null) ?? fake;
        var label = await provider.CreateLabelAsync(
            new LabelRequest("standard", Placeholder, Placeholder,
                new Parcel(package.WeightGrams, package.LengthMm, package.WidthMm, package.HeightMm)), ct);
        package.ApplyLabel(label, clock.GetUtcNow());

        // Carrier-cost accrual (phase 1): a free/void label (CostMinor == 0) has nothing to accrue,
        // so skip the event entirely — the Payments consumer would otherwise reject it anyway.
        // Publish BEFORE the one SaveChangesAsync below (mirrors AdminShipmentsEndpoints.
        // AssignTracking) so the bus outbox commits the label change and the event atomically —
        // no window where the label persists but a save failure loses the event forever.
        // Re-buying a label for the same package publishes again; the consumer is idempotent by
        // PackageId (the journal reference), so a re-publish never double-posts.
        if (label.CostMinor > 0)
        {
            var shipment = await db.Shipments.AsNoTracking().FirstOrDefaultAsync(s => s.Id == package.ShipmentId, ct);
            if (shipment is not null)
            {
                await publisher.Publish(new ShippingLabelPurchased(
                    package.Id, package.ShipmentId, shipment.OrderId, package.TenantId,
                    label.Carrier.ToString(), label.CostMinor, label.Currency), ct);
            }
        }

        if (staged is not null)
        {
            await staged(package, ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        return package;
    }

    public async Task<Package?> RefreshTrackingAsync(
        Guid tenantId, Guid packageId, CancellationToken ct, Func<Package, CancellationToken, Task>? staged = null)
    {
        var package = await db.Packages.FirstOrDefaultAsync(p => p.Id == packageId && p.TenantId == tenantId, ct);
        if (package?.TrackingNumber is null)
        {
            return package;
        }

        ICarrierTrackingProvider provider = (package.Carrier is { } code ? registry.Tracking(code) : null) ?? fake;
        var status = await provider.GetTrackingAsync(package.TrackingNumber, ct);
        package.ApplyTracking(status, clock.GetUtcNow());
        if (staged is not null)
        {
            await staged(package, ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        return package;
    }

    public Task<List<Package>> ListPackagesAsync(Guid tenantId, Guid shipmentId, CancellationToken ct) =>
        db.Packages.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.ShipmentId == shipmentId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(ct);
}
