using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Catalog.Domain;

namespace ThreeCommerce.Catalog.Infrastructure.Importers;

/// <summary>
/// Deterministic sample-data importer (ADR-0004): seeded RNG, ≥10k SKUs, ~0.4%
/// deliberately invalid rows to exercise rejection paths. Rerun-idempotent —
/// upserts by slug, so a second run updates instead of duplicating.
/// </summary>
public sealed class SampleDataImporter(
    CatalogDbContext db,
    IPublishEndpoint publisher,
    Microsoft.Extensions.Configuration.IConfiguration configuration,
    ILogger<SampleDataImporter> logger) : ISupplierImporter
{
    // Default 10,500 (FR-1). Lower it via Importer:TargetRows to keep CI/dev loads light.
    private readonly int _targetRows =
        Microsoft.Extensions.Configuration.ConfigurationBinder.GetValue<int>(configuration, "Importer:TargetRows", 10_500);
    // The store's single currency (ADR-0015). Data model is per-entity currency, so this is
    // just the origin; multi-currency *display* (FX) remains a future storefront concern.
    private readonly string _currency = configuration["Store:Currency"] ?? "EUR";
    private readonly Guid _tenantId = Guid.TryParse(configuration["Tenancy:DefaultTenantId"], out var tenantId)
        ? tenantId
        : Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const int BatchSize = 500;
    private const int Seed = 42;

    private static readonly string[] CategoryNames =
        ["Audio", "Computing", "Phones", "Gaming", "Home", "Kitchen", "Fitness", "Outdoor", "Toys", "Office", "Lighting", "Wearables"];
    private static readonly string[] Brands =
        ["Acmetек", "Borealis", "Cryon", "Dektra", "Elumen", "Fjordic", "Gravix", "Helix", "Ionware", "Juno", "Kantor", "Lumina", "Mistral", "Nexa", "Orbis", "Pylon", "Quanta", "Rivet", "Solace", "Tundra"];
    private static readonly string[] Adjectives =
        ["Wireless", "Compact", "Ergonomic", "Portable", "Smart", "Ultra", "Pro", "Classic", "Foldable", "Rugged", "Silent", "Rapid"];
    private static readonly string[] Nouns =
        ["Headphones", "Speaker", "Keyboard", "Mouse", "Monitor", "Charger", "Lamp", "Bottle", "Backpack", "Tripod", "Blender", "Kettle", "Mat", "Band", "Hub", "Stand", "Case", "Cable"];
    private static readonly string[] Colors = ["black", "white", "silver", "blue", "red", "green"];
    private static readonly string[] Sizes = ["s", "m", "l"];
    private static readonly string[] Materials = ["aluminium", "plastic", "steel", "fabric", "bamboo"];

    /// <summary>Per-type presentation so each product reads naturally for its kind.</summary>
    private readonly record struct Flavour(string TitleSuffix, string Blurb);

    private static readonly IReadOnlyDictionary<ProductType, Flavour> TypeFlavour = new Dictionary<ProductType, Flavour>
    {
        [ProductType.Physical] = new("", "A physical product shipped from the warehouse; ships in 2–3 business days."),
        [ProductType.Digital] = new(" (Digital Download)", "A digital download — delivered instantly to your account, nothing ships."),
        [ProductType.Subscription] = new(" — Monthly Subscription", "A recurring subscription billed monthly; cancel anytime from your account."),
        [ProductType.Service] = new(" (Service)", "A professional service delivered by our team; scheduled after checkout."),
        [ProductType.UsageBased] = new(" — Pay As You Go", "A usage-based product metered per unit; you are billed for what you use."),
    };

    /// <summary>Weighted type mix so the catalog is a realistic blend, not all-physical.</summary>
    private static ProductType PickType(Random rng) => rng.Next(100) switch
    {
        < 55 => ProductType.Physical,     // 55%
        < 70 => ProductType.Digital,      // 15%
        < 82 => ProductType.Subscription, // 12%
        < 92 => ProductType.Service,      // 10%
        _ => ProductType.UsageBased,      //  8%
    };

    public string Name => "sample-data";

    public async Task<ImportRunResult> RunAsync(CancellationToken ct)
    {
        var run = new ImportRun
        {
            Id = Guid.CreateVersion7(),
            Importer = Name,
            StartedAt = DateTimeOffset.UtcNow,
        };
        db.ImportRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var categories = await EnsureCategoriesAsync(ct);
        var existingBySlug = await db.Products.Include(p => p.Variants).ThenInclude(v => v.Prices)
            .Where(p => p.TenantId == _tenantId)
            .ToDictionaryAsync(p => p.Slug, ct);

        int read = 0, accepted = 0, rejected = 0, pendingInBatch = 0;
        var rejections = new List<string>();

        for (var i = 0; i < _targetRows; i++)
        {
            ct.ThrowIfCancellationRequested();
            read++;

            // Per-row seeded RNG: row i is fully deterministic and independent of any
            // other row, so slugs are stable and re-imports upsert idempotently.
            var rng = new Random(unchecked(Seed + i));

            var brand = Brands[rng.Next(Brands.Length)];
            // A realistic catalog is a MIX of product types, not all-physical. Roll a weighted type
            // per row (deterministic) and let it shape the noun, title suffix, price cadence and
            // variant count so browsing the catalog shows physical goods, digital downloads,
            // subscriptions, services and metered/usage products side by side.
            var productType = PickType(rng);
            var flavour = TypeFlavour[productType];
            // Keep the original noun vocabulary (search terms stay stable); the type shows via a suffix.
            var title = $"{brand} {Adjectives[rng.Next(Adjectives.Length)]} {Nouns[rng.Next(Nouns.Length)]} {i % 97}{flavour.TitleSuffix}";
            var basePrice = 500L + rng.Next(1, 4000) * 25L;
            // Subscriptions/usage/services are single-offering (no size/color variants); physical/digital vary.
            var variantCount = productType is ProductType.Physical or ProductType.Digital ? 1 + rng.Next(3) : 1;

            // Deliberate bad rows: every 250th has a non-positive price; every 251st an empty title.
            if (i % 250 == 249)
            {
                basePrice = 0;
            }

            if (i % 251 == 250)
            {
                title = "  ";
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                rejected++;
                Reject(rejections, $"row {i}: empty title");
                continue;
            }

            if (basePrice <= 0)
            {
                rejected++;
                Reject(rejections, $"row {i}: non-positive price");
                continue;
            }

            var slug = $"p-{i:d5}-{Slugify(title)}";
            var category = categories[rng.Next(categories.Count)];
            var attributes = new Dictionary<string, string>
            {
                ["color"] = Colors[rng.Next(Colors.Length)],
                ["size"] = Sizes[rng.Next(Sizes.Length)],
                ["material"] = Materials[rng.Next(Materials.Length)],
            };
            var images = new List<string> { $"https://picsum.photos/seed/{slug}/600/600" };
            var description = $"The {title} by {brand}. {flavour.Blurb}";

            if (existingBySlug.TryGetValue(slug, out var existing))
            {
                existing.Title = title;
                existing.Brand = brand;
                existing.Description = description;
                existing.ProductType = productType;
                existing.CategoryId = category.Id;
                existing.Attributes = attributes;
                existing.ImageUrls = images;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                for (var v = 0; v < existing.Variants.Count; v++)
                {
                    var vv = existing.Variants[v];
                    vv.PriceMinor = basePrice + v * 500;
                    // Reconcile in place (update matching currency rows, add missing) — Clear()+re-add
                    // churned ~30k delete/insert pairs per re-import and blew up with
                    // DbUpdateConcurrencyException, making the importer non-idempotent (rev_11).
                    foreach (var pr in DemoPrices(vv.Id, vv.PriceMinor))
                    {
                        var row = vv.Prices.FirstOrDefault(p => p.Currency == pr.Currency);
                        if (row is null)
                        {
                            vv.Prices.Add(pr);
                        }
                        else
                        {
                            row.PriceMinor = pr.PriceMinor;
                        }
                    }
                }

                await PublishUpsertedAsync(existing, ct);
            }
            else
            {
                var product = new Product
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = _tenantId,
                    Slug = slug,
                    Title = title,
                    Brand = brand,
                    Description = description,
                    ProductType = productType,
                    CategoryId = category.Id,
                    Attributes = attributes,
                    ImageUrls = images,
                    SupplierRef = $"sample:{i}",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                for (var v = 0; v < variantCount; v++)
                {
                    var variant = new Variant
                    {
                        Id = Guid.CreateVersion7(),
                        ProductId = product.Id,
                        Sku = $"SKU-{i:d5}-{v}",
                        PriceMinor = basePrice + v * 500,
                        Currency = _currency,
                        StockQuantity = rng.Next(0, 200),
                    };
                    foreach (var pr in DemoPrices(variant.Id, variant.PriceMinor))
                    {
                        variant.Prices.Add(pr);
                    }

                    product.Variants.Add(variant);
                }

                db.Products.Add(product);
                await PublishUpsertedAsync(product, ct);
                // ADR-0079: a new product's sale status (Active). A re-import never changes status, so it re-states nothing.
                await publisher.Publish(ProductFacts.StatusOf(product), ct);
            }

            accepted++;
            if (++pendingInBatch >= BatchSize)
            {
                await db.SaveChangesAsync(ct);
                pendingInBatch = 0;
            }
        }

        run.RowsRead = read;
        run.Accepted = accepted;
        run.Rejected = rejected;
        run.SampleRejections = rejections;
        run.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Import {Run}: read={Read} accepted={Accepted} rejected={Rejected}",
            run.Id, read, accepted, rejected);

        return new ImportRunResult(run.Id, read, accepted, rejected, rejections);
    }

    private Task PublishUpsertedAsync(Product product, CancellationToken ct) =>
        publisher.Publish(new ProductUpserted(
            product.Id,
            product.Slug,
            product.Title,
            product.Variants.Count > 0 ? product.Variants.Min(v => v.PriceMinor) : 0,
            product.Variants.FirstOrDefault()?.Currency ?? _currency,
            product.ImageUrls.FirstOrDefault(),
            product.Variants.Select(v => new ProductVariantUpserted(
                v.Id, v.Sku, v.PriceMinor, v.Currency, v.StockQuantity,
                v.Prices.Select(p => new VariantCurrencyPrice(p.Currency, p.PriceMinor)).ToList(),
                v.ShipWeightGrams, v.ShipLengthMm, v.ShipWidthMm, v.ShipHeightMm)).ToList()), ct);

    // Demo per-currency prices for seed data only (NOT runtime FX): the tenant would set these
    // explicitly in the admin. Derived once from the base (EUR) so AU/US demo storefronts have prices.
    // Per-currency shelf prices (ADR-0038) for the demo storefront currencies, so each store can sell
    // products priced in its own currency. Factors are rough EUR→X rates — display only, no live FX.
    // The factor folds in the currency's decimal places (baseMinor is EUR cents). JPY is the 0-decimal
    // example (currency_4): factor ~1.6 turns a €20.00 (2000-cent) base into ¥3,200 (stored minor IS whole
    // yen). KWD is the 3-decimal example: factor ~3.3 turns that base into 6.600 KWD (6600 thousandths).
    private static readonly (string Currency, double Factor)[] DemoCurrencies =
        [("EUR", 1.0), ("AUD", 1.65), ("USD", 1.08), ("CAD", 1.47), ("GBP", 0.85), ("CNY", 7.6), ("JPY", 1.6), ("KWD", 3.3)];

    private static IEnumerable<VariantPrice> DemoPrices(Guid variantId, long baseMinor) =>
        DemoCurrencies.Select(c => new VariantPrice
        {
            Id = Guid.CreateVersion7(),
            VariantId = variantId,
            Currency = c.Currency,
            PriceMinor = (long)Math.Round(baseMinor * c.Factor),
        });

    private async Task<List<Category>> EnsureCategoriesAsync(CancellationToken ct)
    {
        var existing = await db.Categories.Where(c => c.TenantId == _tenantId).ToListAsync(ct);
        if (existing.Count > 0)
        {
            return existing;
        }

        var categories = CategoryNames.Select(name => new Category
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = name,
            Slug = Slugify(name),
        }).ToList();
        db.Categories.AddRange(categories);
        await db.SaveChangesAsync(ct);
        return categories;
    }

    private static void Reject(List<string> rejections, string reason)
    {
        if (rejections.Count < 50)
        {
            rejections.Add(reason);
        }
    }

    private static string Slugify(string value) =>
        new(value.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')
            .ToArray());
}
