using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;

namespace ThreeCommerce.Catalog.Api.Endpoints;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdmin(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin")
            .WithTags("Admin")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/import-runs", ListImportRuns);
        group.MapPost("/import-runs", TriggerImport);

        // FR-12 catalog editor (BL-2): full create/edit over variants, stock, images, attributes.
        group.MapGet("/products", ListProducts);
        group.MapGet("/products/{id:guid}", GetProduct);
        group.MapPost("/products", CreateProduct);
        group.MapPut("/products/{id:guid}", UpdateProduct);
        group.MapDelete("/products/{id:guid}", DeleteProduct);

        // ADR-0079: re-publish every product's sale status + publication state of a tenant (backfill / repair).
        group.MapPost("/products/republish-facts", RequestProductFactsRepublish);

        // Tenant-scoped catalog feature switches (mandatory per-country ship rules).
        group.MapGet("/settings", GetSettings);
        group.MapPut("/settings", UpdateSettings);

        return app;
    }

    // The sample/supplier importer writes into the host's configured default tenant (Tenancy:DefaultTenantId), and import
    // runs carry no tenant of their own — so only a caller who may act for that tenant sees or triggers them (audit D3).
    private static async Task<Results<Ok<List<ImportRunResponse>>, ProblemHttpResult>> ListImportRuns(
        CatalogDbContext db, ClaimsPrincipal user, IConfiguration config, CancellationToken cancellationToken)
    {
        if (!AdminTenant.Owns(user, DefaultTenantId(config)))
        {
            return AdminTenant.Forbidden("Import runs belong to the platform's own tenant.");
        }

        var runs = await db.ImportRuns.AsNoTracking()
            .OrderByDescending(r => r.StartedAt)
            .Take(50)
            .Select(r => new ImportRunResponse(
                r.Id, r.Importer, r.StartedAt, r.CompletedAt, r.RowsRead, r.Accepted, r.Rejected, r.SampleRejections))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(runs);
    }

    /// <summary>
    /// Synchronous in v1 (seconds-to-minutes for 10k rows) — acceptable for an
    /// admin-only endpoint; goes async behind the bus when real feeds arrive. The gateway routes this one call
    /// through its own `catalog-import` cluster with a 5-minute activity timeout (every other request: 30 s), and
    /// the import is incremental, so a re-import that changes nothing writes nothing (ADR-0087).
    /// </summary>
    private static async Task<Results<Created<ImportRunResponse>, ProblemHttpResult>> TriggerImport(
        ISupplierImporter importer, ClaimsPrincipal user, IConfiguration config, IAuditRecorder audit,
        CatalogDbContext db, CancellationToken cancellationToken)
    {
        if (!AdminTenant.Owns(user, DefaultTenantId(config)))
        {
            return AdminTenant.Forbidden("The importer writes into the platform's own tenant.");
        }

        var result = await importer.RunAsync(cancellationToken);
        // Audit E5 (ADR-0098): the importer commits in its own scope, so the operator-triggered run is audited here once it has
        // happened (a failed import throws before this line and records nothing).
        await audit.RecordAsync(user.Mutation(
            DefaultTenantId(config), "ImportRun", result.RunId.ToString(), "catalog.import.run",
            $"{importer.Name}: {result.RowsRead} read, {result.Accepted} accepted, {result.Rejected} rejected"), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Created($"/admin/import-runs/{result.RunId}", new ImportRunResponse(
            result.RunId, importer.Name, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            result.RowsRead, result.Accepted, result.Rejected, result.SampleRejections.ToList()));
    }

    private static async Task<Results<Ok<List<ProductListItem>>, ProblemHttpResult>> ListProducts(
        CatalogDbContext db, ClaimsPrincipal user, Guid? tenantId, string? q, int page = 1, int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        // Audit D3 (ADR-0093): the acting tenant's products only.
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var query = db.Products.AsNoTracking().Where(p => p.TenantId == tenant);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(p => EF.Functions.ILike(p.Title, $"%{term}%") || EF.Functions.ILike(p.Slug, $"%{term}%"));
        }

        var items = await query
            .OrderBy(p => p.Title)
            .Skip((Math.Max(page, 1) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 200))
            .Select(p => new ProductListItem(
                p.Id,
                p.Slug,
                p.Title,
                p.Brand,
                p.Variants.Count,
                p.Variants.Count > 0 ? p.Variants.Min(v => v.PriceMinor) : 0,
                p.Variants.Sum(v => v.StockQuantity),
                p.ImageUrls.FirstOrDefault(),
                p.ProductType == 0 ? ProductType.Physical : p.ProductType))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(items);
    }

    private static async Task<Results<Ok<ProductEditorDto>, NotFound>> GetProduct(
        Guid id, ClaimsPrincipal user, CatalogDbContext db, CancellationToken cancellationToken)
    {
        var product = await db.Products.AsNoTracking().Include(p => p.Variants).ThenInclude(v => v.Prices)
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        return product is null || !AdminTenant.Owns(user, product.TenantId) ? TypedResults.NotFound() : TypedResults.Ok(ToEditorDto(product));
    }

    private static async Task<Results<Created<ProductEditorDto>, Conflict<string>, ValidationProblem, ProblemHttpResult>> CreateProduct(
        ProductWriteRequest request, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user,
        IConfiguration config, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (Validate(request) is { } problem)
        {
            return problem;
        }

        LogIgnoredStock(request, loggers);

        // Audit D3 (ADR-0093): the caller's own tenant; a named other tenant only for platform staff.
        if (AdminTenant.Resolve(user, request.TenantId, out var tenantId) is { } forbidden)
        {
            return forbidden;
        }

        // A brand-new product has no existing rules, so null/empty would leave it with none.
        if (await RequireShipRulesProblem(db, tenantId, request, existingRuleCount: 0, cancellationToken) is { } shipRuleProblem)
        {
            return shipRuleProblem;
        }

        if (await db.Products.AnyAsync(p => p.TenantId == tenantId && p.Slug == request.Slug, cancellationToken))
        {
            return TypedResults.Conflict($"A product with slug '{request.Slug}' already exists.");
        }

        if (!await db.Categories.AnyAsync(c => c.Id == request.CategoryId && c.TenantId == tenantId, cancellationToken))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.CategoryId)] = ["A valid category is required (products without one are not searchable)."],
            });
        }

        if (await ValidateVariantCurrenciesAsync(db, tenantId, request, cancellationToken) is { } currencyProblem)
        {
            return currencyProblem;
        }

        var defaultCurrency = config["Store:Currency"] ?? "EUR";
        var now = time.GetUtcNow();
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Slug = request.Slug,
            Title = request.Title,
            Brand = request.Brand,
            Description = request.Description ?? string.Empty,
            CategoryId = request.CategoryId,
            Attributes = request.Attributes ?? [],
            ImageUrls = request.ImageUrls ?? [],
            Status = request.Status ?? ProductStatus.Active,
            ProductType = request.ProductType ?? ProductType.Physical,
            CreatedAt = now,
            UpdatedAt = now,
        };
        foreach (var v in request.Variants)
        {
            var variant = new Variant
            {
                Id = Guid.CreateVersion7(),
                ProductId = product.Id,
                Sku = v.Sku,
                PriceMinor = v.PriceMinor,
                Currency = string.IsNullOrWhiteSpace(v.Currency) ? defaultCurrency : v.Currency!,
                WeightGrams = v.WeightGrams,
                LengthMm = v.LengthMm,
                WidthMm = v.WidthMm,
                HeightMm = v.HeightMm,
                PackageWeightGrams = v.PackageWeightGrams,
                PackageLengthMm = v.PackageLengthMm,
                PackageWidthMm = v.PackageWidthMm,
                PackageHeightMm = v.PackageHeightMm,
            };
            foreach (var (cur, price) in NormalizePrices(v.Prices))
            {
                variant.Prices.Add(new VariantPrice { Id = Guid.CreateVersion7(), VariantId = variant.Id, Currency = cur, PriceMinor = price });
            }

            product.Variants.Add(variant);
        }

        try
        {
            product.SetShipRules(request.ShipRules?.Select(r => new ProductShipRule(r.CountryCode, r.ChargeDestinationTax, r.ShippingCovered)), now);
        }
        catch (CatalogRuleException ex)
        {
            // A malformed country code is a client error — surface a 400, not a 500 (mirrors the Storefront paths).
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["ShipRules"] = [ex.Message] });
        }

        db.Products.Add(product);
        await PublishUpsertedAsync(publisher, product, defaultCurrency, cancellationToken);
        // ADR-0079: the sale status rides the same outbox transaction, so Ordering never sells an Inactive product.
        await publisher.Publish(ProductFacts.StatusOf(product), cancellationToken);
        await audit.RecordAsync(user.Mutation(
            product.TenantId, "Product", product.Id.ToString(), "catalog.product.create", product.Title), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Created($"/admin/products/{product.Id}", ToEditorDto(product));
    }

    private static async Task<Results<Ok<ProductEditorDto>, NotFound, Conflict<string>, ValidationProblem, ProblemHttpResult>> UpdateProduct(
        Guid id, ProductWriteRequest request, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user,
        IConfiguration config, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (Validate(request) is { } problem)
        {
            return problem;
        }

        LogIgnoredStock(request, loggers);

        var product = await db.Products.Include(p => p.Variants).ThenInclude(v => v.Prices)
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product is null || !AdminTenant.Owns(user, product.TenantId))
        {
            return TypedResults.NotFound();
        }

        // A product moves to another tenant only if the caller may act for that tenant too (audit D3).
        if (AdminTenant.Resolve(user, request.TenantId ?? product.TenantId, out var tenantId) is { } forbidden)
        {
            return forbidden;
        }

        // A null ShipRules keeps the product's current rules, so an already-ruled product still satisfies
        // the mandatory gate even when the PUT omits the field (see RequireShipRulesProblem).
        if (await RequireShipRulesProblem(db, tenantId, request, product.ShipRules.Count, cancellationToken) is { } shipRuleProblem)
        {
            return shipRuleProblem;
        }

        if (await db.Products.AnyAsync(p => p.TenantId == tenantId && p.Slug == request.Slug && p.Id != id, cancellationToken))
        {
            return TypedResults.Conflict($"A product with slug '{request.Slug}' already exists.");
        }

        if (!await db.Categories.AnyAsync(c => c.Id == request.CategoryId && c.TenantId == tenantId, cancellationToken))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.CategoryId)] = ["A valid category is required (products without one are not searchable)."],
            });
        }

        if (await ValidateVariantCurrenciesAsync(db, tenantId, request, cancellationToken) is { } currencyProblem)
        {
            return currencyProblem;
        }

        var defaultCurrency = config["Store:Currency"] ?? "EUR";
        product.TenantId = tenantId;
        product.Slug = request.Slug;
        product.Title = request.Title;
        product.Brand = request.Brand;
        product.Description = request.Description ?? string.Empty;
        product.CategoryId = request.CategoryId;
        product.Attributes = request.Attributes ?? [];
        product.ImageUrls = request.ImageUrls ?? [];
        product.Status = request.Status ?? product.Status; // preserve current status when the editor omits it
        product.ProductType = request.ProductType ?? product.ProductType; // preserve type when omitted
        product.UpdatedAt = time.GetUtcNow();
        try
        {
            product.SetShipRules(request.ShipRules?.Select(r => new ProductShipRule(r.CountryCode, r.ChargeDestinationTax, r.ShippingCovered)), product.UpdatedAt);
        }
        catch (CatalogRuleException ex)
        {
            // A malformed country code is a client error — surface a 400, not a 500 (mirrors the Storefront paths).
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["ShipRules"] = [ex.Message] });
        }

        // Reconcile variants: update matched, add new (Id null/empty), remove the rest.
        var keptIds = new HashSet<Guid>();
        foreach (var v in request.Variants)
        {
            var existing = v.Id is { } vid && vid != Guid.Empty
                ? product.Variants.FirstOrDefault(x => x.Id == vid)
                : null;
            if (existing is null)
            {
                existing = new Variant { Id = Guid.CreateVersion7(), ProductId = product.Id, Sku = v.Sku, Currency = defaultCurrency };
                product.Variants.Add(existing);
                // A new client-keyed child added via a TRACKED parent's nav is inferred Modified by
                // DetectChanges (UPDATE → 0 rows → DbUpdateConcurrencyException); add it through the
                // context so EF marks it Added.
                db.Variants.Add(existing);
            }

            existing.Sku = v.Sku;
            existing.PriceMinor = v.PriceMinor;
            existing.Currency = string.IsNullOrWhiteSpace(v.Currency) ? defaultCurrency : v.Currency!;
            existing.WeightGrams = v.WeightGrams;
            existing.LengthMm = v.LengthMm;
            existing.WidthMm = v.WidthMm;
            existing.HeightMm = v.HeightMm;
            existing.PackageWeightGrams = v.PackageWeightGrams;
            existing.PackageLengthMm = v.PackageLengthMm;
            existing.PackageWidthMm = v.PackageWidthMm;
            existing.PackageHeightMm = v.PackageHeightMm;

            // Reconcile per-currency prices for this variant.
            var keptCurrencies = new HashSet<string>();
            foreach (var (cur, price) in NormalizePrices(v.Prices))
            {
                var ep = existing.Prices.FirstOrDefault(x => x.Currency == cur);
                if (ep is null)
                {
                    var newPrice = new VariantPrice { Id = Guid.CreateVersion7(), VariantId = existing.Id, Currency = cur, PriceMinor = price };
                    existing.Prices.Add(newPrice);
                    db.VariantPrices.Add(newPrice); // force Added; a tracked-parent nav Add is inferred Modified
                }
                else
                {
                    ep.PriceMinor = price;
                }

                keptCurrencies.Add(cur);
            }

            foreach (var rp in existing.Prices.Where(x => !keptCurrencies.Contains(x.Currency)).ToList())
            {
                existing.Prices.Remove(rp);
                db.Remove(rp);
            }

            keptIds.Add(existing.Id);
        }

        var removed = product.Variants.Where(v => !keptIds.Contains(v.Id)).ToList();
        foreach (var r in removed)
        {
            product.Variants.Remove(r);
            db.Remove(r);
        }

        await PublishUpsertedAsync(publisher, product, defaultCurrency, cancellationToken);
        // ADR-0079: every save re-states the sale status (AsOf = UpdatedAt), so an Inactive product stops selling.
        await publisher.Publish(ProductFacts.StatusOf(product), cancellationToken);
        await audit.RecordAsync(user.Mutation(
            product.TenantId, "Product", product.Id.ToString(), "catalog.product.update", product.Title), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(ToEditorDto(product));
    }

    /// <summary>
    /// Deletes a product. Other services learn it (ADR-0079): a <see cref="ProductStatusChanged"/> tombstone
    /// (<c>Deleted</c>, terminal) and every offer of the product deactivated with its <see cref="OfferChanged"/> —
    /// offers have no FK to products, so without this a deleted product's offers would stay Active everywhere.
    /// All in the same outbox transaction as the delete.
    /// </summary>
    private static async Task<Results<NoContent, NotFound>> DeleteProduct(
        Guid id, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var product = await db.Products.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product is null || !AdminTenant.Owns(user, product.TenantId))
        {
            return TypedResults.NotFound();
        }

        var now = time.GetUtcNow();
        var offers = await db.Offers.Where(o => o.ProductId == product.Id && o.TenantId == product.TenantId)
            .ToListAsync(cancellationToken);
        foreach (var offer in offers.Where(o => o.IsActive))
        {
            offer.Deactivate(now);
            await publisher.Publish(OfferEndpoints.ToEvent(offer, product.ProductType), cancellationToken);
        }

        db.Products.Remove(product);
        await publisher.Publish(ProductFacts.Deleted(product, now), cancellationToken);
        await audit.RecordAsync(user.Mutation(
            product.TenantId, "Product", product.Id.ToString(), "catalog.product.delete", product.Title), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Re-publishes the sale status of every product of the tenant and the state of every publication of a product that
    /// still exists (ADR-0079): the backfill for Ordering copies that predate these facts, and the repair for a consumer
    /// that missed one. ASYNCHRONOUS — 202 at once: the work runs as a chain of <see cref="RepublishProductFacts"/>
    /// batches (<see cref="ProductFactsRepublisher.BatchSize"/> each, one outbox transaction per batch), so a catalogue of
    /// any size never outlives the gateway's request timeout. Idempotent. Audited in the same unit of work as the command.
    /// </summary>
    private static async Task<Results<Accepted<RepublishProductFacts>, ProblemHttpResult>> RequestProductFactsRepublish(
        Guid? tenantId, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var command = new RepublishProductFacts(tenant);
        await publisher.Publish(command, cancellationToken);
        // ADR-0083: the tenant's storefront configs too (a handful of rows, same outbox tx), so every consumer's copy
        // carries the visibility fields — a copy projected before them is treated as not public until it does.
        var storefronts = await db.Storefronts.AsNoTracking()
            .Where(s => s.TenantId == command.TenantId).ToListAsync(cancellationToken);
        foreach (var storefront in storefronts)
        {
            await StorefrontEndpoints.PublishConfigAsync(publisher, storefront, cancellationToken);
        }

        await audit.RecordAsync(user.Mutation(
            command.TenantId, "Catalog", command.TenantId.ToString(), "catalog.product.republish_facts",
            "Re-publish product sale status + publications + storefront configs"), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Accepted((string?)null, command);
    }

    private static async Task<Results<Ok<CatalogSettingsResponse>, ProblemHttpResult>> GetSettings(
        CatalogDbContext db, ClaimsPrincipal user, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var settings = await db.TenantCatalogSettings.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenant, cancellationToken);
        return TypedResults.Ok(new CatalogSettingsResponse(tenant, settings?.RequireProductShipRules ?? false));
    }

    private static async Task<Results<Ok<CatalogSettingsResponse>, ProblemHttpResult>> UpdateSettings(
        CatalogSettingsRequest request, CatalogDbContext db, IAuditRecorder audit, ClaimsPrincipal user,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, request.TenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var settings = await db.TenantCatalogSettings.SingleOrDefaultAsync(s => s.TenantId == tenant, cancellationToken);
        if (settings is null)
        {
            settings = new TenantCatalogSettings { TenantId = tenant };
            db.TenantCatalogSettings.Add(settings);
        }

        settings.RequireProductShipRules = request.RequireProductShipRules;
        settings.UpdatedAt = time.GetUtcNow();
        await audit.RecordAsync(user.Mutation(
            tenant, "CatalogSettings", tenant.ToString(), "catalog.settings.update", $"RequireProductShipRules={request.RequireProductShipRules}"), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(new CatalogSettingsResponse(tenant, settings.RequireProductShipRules));
    }

    // When the tenant's mandatory gate is on, a product write must not leave the product with zero ship
    // rules. SetShipRules(null) KEEPS the product's existing rules, so a PUT that omits the field on an
    // already-ruled product still satisfies the gate; only a product that would end up with no rules —
    // a new product with null/empty, or an explicit empty list that clears them — trips it.
    private static async Task<ValidationProblem?> RequireShipRulesProblem(
        CatalogDbContext db, Guid tenantId, ProductWriteRequest request, int existingRuleCount, CancellationToken cancellationToken)
    {
        var settings = await db.TenantCatalogSettings.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenantId, cancellationToken);
        if (settings?.RequireProductShipRules != true)
        {
            return null;
        }

        var wouldEndWithNoRules = request.ShipRules is null
            ? existingRuleCount == 0        // null leaves the existing rules in place
            : request.ShipRules.Count == 0; // an explicit empty list clears them
        if (wouldEndWithNoRules)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["ShipRules"] = ["At least one per-country ship rule is required."],
            });
        }

        return null;
    }

    private static Task PublishUpsertedAsync(IPublishEndpoint publisher, Product product, string fallbackCurrency, CancellationToken ct) =>
        publisher.Publish(new ProductUpserted(
            product.Id,
            product.Slug,
            product.Title,
            product.Variants.Count > 0 ? product.Variants.Min(v => v.PriceMinor) : 0,
            product.Variants.FirstOrDefault()?.Currency ?? fallbackCurrency,
            product.ImageUrls.FirstOrDefault(),
            product.Variants.Select(v => new ProductVariantUpserted(
                v.Id, v.Sku, v.PriceMinor, v.Currency, v.StockQuantity,
                v.Prices.Select(p => new VariantCurrencyPrice(p.Currency, p.PriceMinor)).ToList(),
                v.ShipWeightGrams, v.ShipLengthMm, v.ShipWidthMm, v.ShipHeightMm)).ToList(),
            product.ShipRules.Select(r => new ProductShipRuleContract(r.CountryCode, r.ChargeDestinationTax, r.ShippingCovered)).ToList(),
            AsOf: product.UpdatedAt), ct); // ADR-0100: an overtaken upsert never restores old prices

    /// <summary>
    /// Validates every variant currency against the projected registry (currency_2), mirroring
    /// <c>StorefrontEndpoints.ValidateCurrencyAsync</c>: the base <see cref="VariantWriteDto.Currency"/>
    /// (only when the request supplies one — an empty one is defaulted later, so it is not validated) and
    /// every non-empty <see cref="CurrencyPriceDto.Currency"/>. Enforced only once the registry has been
    /// projected for the tenant — an absent projection (fresh environment) allows any code. Returns a
    /// validation problem listing the offending code(s), else null.
    /// </summary>
    private static async Task<ValidationProblem?> ValidateVariantCurrenciesAsync(
        CatalogDbContext db, Guid tenantId, ProductWriteRequest request, CancellationToken ct)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in request.Variants ?? [])
        {
            if (!string.IsNullOrWhiteSpace(v.Currency))
            {
                codes.Add(v.Currency.Trim().ToUpperInvariant());
            }

            foreach (var p in v.Prices ?? [])
            {
                var cur = (p.Currency ?? string.Empty).Trim().ToUpperInvariant();
                if (cur.Length > 0)
                {
                    codes.Add(cur);
                }
            }
        }

        if (codes.Count == 0 || !await db.SupportedCurrencies.AnyAsync(c => c.TenantId == tenantId, ct))
        {
            return null; // nothing to validate, or registry not projected yet → don't block
        }

        var enabled = await db.SupportedCurrencies
            .Where(c => c.TenantId == tenantId && c.Enabled)
            .Select(c => c.Code)
            .ToListAsync(ct);
        var offending = codes.Where(c => !enabled.Contains(c)).OrderBy(c => c, StringComparer.Ordinal).ToList();
        if (offending.Count == 0)
        {
            return null;
        }

        return TypedResults.ValidationProblem(new Dictionary<string, string[]>
        {
            ["Currency"] = [$"Currency '{string.Join("', '", offending)}' is not a registered, enabled currency. Add or enable it under Currencies first."],
        });
    }

    // Normalize tenant-entered per-currency prices: 3-letter upper ISO, last write wins per currency, drop blanks.
    private static IEnumerable<(string Currency, long PriceMinor)> NormalizePrices(List<CurrencyPriceDto>? prices)
    {
        if (prices is null)
        {
            yield break;
        }

        var seen = new HashSet<string>();
        foreach (var p in prices)
        {
            var cur = (p.Currency ?? string.Empty).Trim().ToUpperInvariant();
            if (cur.Length == 3 && p.PriceMinor >= 0 && seen.Add(cur))
            {
                yield return (cur, p.PriceMinor);
            }
        }
    }

    private static ValidationProblem? Validate(ProductWriteRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Slug)) errors[nameof(request.Slug)] = ["Slug is required."];
        if (string.IsNullOrWhiteSpace(request.Title)) errors[nameof(request.Title)] = ["Title is required."];
        if (string.IsNullOrWhiteSpace(request.Brand)) errors[nameof(request.Brand)] = ["Brand is required."];
        if (request.Variants is null || request.Variants.Count == 0)
            errors[nameof(request.Variants)] = ["At least one variant is required."];
        else
        {
            for (var i = 0; i < request.Variants.Count; i++)
            {
                var v = request.Variants[i];
                if (string.IsNullOrWhiteSpace(v.Sku)) errors[$"Variants[{i}].Sku"] = ["SKU is required."];
                if (v.PriceMinor < 0) errors[$"Variants[{i}].PriceMinor"] = ["Price cannot be negative."];
            }
        }

        return errors.Count > 0 ? TypedResults.ValidationProblem(errors) : null;
    }

    // ADR-0101: an old client may still send variants[].stockQuantity; the mirror is Fulfillment's, so it is ignored.
    private static void LogIgnoredStock(ProductWriteRequest request, ILoggerFactory loggers)
    {
        if (request.Variants?.Any(v => v.StockQuantity is not null) == true)
        {
            loggers.CreateLogger("Catalog.ProductEditor").LogWarning(
                "Ignored variants[].stockQuantity on product save for '{Slug}': stock is owned by Fulfillment (ADR-0028/0101).",
                request.Slug);
        }
    }

    private static Guid DefaultTenantId(IConfiguration config) =>
        Guid.TryParse(config["Tenancy:DefaultTenantId"], out var tenantId)
            ? tenantId
            : Guid.Parse("00000000-0000-0000-0000-000000000001");

    private static ProductEditorDto ToEditorDto(Product p) => new(
        p.Id, p.TenantId, p.Slug, p.Title, p.Brand, p.Description, p.CategoryId, p.Attributes, p.ImageUrls, p.Status,
        p.Variants.Select(v => new VariantEditorDto(v.Id, v.Sku, v.PriceMinor, v.Currency, v.StockQuantity, v.WeightGrams, v.LengthMm, v.WidthMm, v.HeightMm,
            v.PackageWeightGrams, v.PackageLengthMm, v.PackageWidthMm, v.PackageHeightMm,
            v.Prices.Select(pr => new CurrencyPriceDto(pr.Currency, pr.PriceMinor)).ToList())).ToList(),
        p.ProductType == 0 ? ProductType.Physical : p.ProductType,
        p.ShipRules.Select(r => new ProductShipRuleDto(r.CountryCode, r.ChargeDestinationTax, r.ShippingCovered)).ToList());
}

public record ImportRunResponse(
    Guid Id,
    string Importer,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    int RowsRead,
    int Accepted,
    int Rejected,
    IReadOnlyList<string> SampleRejections);

public record ProductListItem(
    Guid Id, string Slug, string Title, string Brand, int VariantCount, long MinPriceMinor, int TotalStock, string? ImageUrl,
    ProductType ProductType);

public record ProductEditorDto(
    Guid Id, Guid TenantId, string Slug, string Title, string Brand, string Description, Guid CategoryId,
    Dictionary<string, string> Attributes, List<string> ImageUrls, ProductStatus Status, List<VariantEditorDto> Variants,
    ProductType ProductType, List<ProductShipRuleDto> ShipRules);

public record VariantEditorDto(Guid Id, string Sku, long PriceMinor, string Currency, int StockQuantity, int? WeightGrams, int? LengthMm, int? WidthMm, int? HeightMm, int? PackageWeightGrams, int? PackageLengthMm, int? PackageWidthMm, int? PackageHeightMm, List<CurrencyPriceDto> Prices);

// Tenant-authored explicit price per currency (no FX).
public record CurrencyPriceDto(string Currency, long PriceMinor);

// Per-product, per-destination ship rule (ISO-2 country or '*' whole-world default).
public record ProductShipRuleDto(string CountryCode, bool ChargeDestinationTax, bool ShippingCovered);

public record ProductWriteRequest(
    Guid? TenantId, string Slug, string Title, string Brand, string? Description, Guid CategoryId,
    Dictionary<string, string>? Attributes, List<string>? ImageUrls, List<VariantWriteDto> Variants,
    ProductStatus? Status = null, ProductType? ProductType = null, List<ProductShipRuleDto>? ShipRules = null);

// Tenant-scoped catalog feature switches surfaced to the Admin portal.
public record CatalogSettingsResponse(Guid TenantId, bool RequireProductShipRules);

public record CatalogSettingsRequest(Guid? TenantId, bool RequireProductShipRules);

public record VariantWriteDto(Guid? Id, string Sku, long PriceMinor, string? Currency, int? WeightGrams = null, int? LengthMm = null, int? WidthMm = null, int? HeightMm = null, int? PackageWeightGrams = null, int? PackageLengthMm = null, int? PackageWidthMm = null, int? PackageHeightMm = null, List<CurrencyPriceDto>? Prices = null,
    // Audit E8 (ADR-0101): Fulfillment owns stock; the Catalog figure is its mirror and is never written from the editor.
    // Accepted so older clients still bind, always ignored (logged by the endpoints).
    int? StockQuantity = null);
