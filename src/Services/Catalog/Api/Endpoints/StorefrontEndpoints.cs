using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Catalog.Infrastructure.Security;

namespace ThreeCommerce.Catalog.Api.Endpoints;

public static class StorefrontEndpoints
{
    public static IEndpointRouteBuilder MapStorefrontAdmin(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin/storefronts")
            .WithTags("Admin Storefronts")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy);

        group.MapGet("/", List);
        group.MapPost("/", Create);
        group.MapPost("/{id:guid}/duplicate", Duplicate)
            .WithSummary("Duplicate a storefront into a fresh private Draft; the copy records the source as duplicatedFromStorefrontId.");
        group.MapPut("/{id:guid}", Update);
        group.MapPost("/{id:guid}/domains", AddDomain);
        group.MapGet("/{id:guid}/readiness", Readiness);
        group.MapPost("/{id:guid}/preview", Preview);
        group.MapPost("/{id:guid}/preview-link", PreviewLink)
            .WithSummary("Mint an expiring preview link that opens this Active or Preview storefront whatever its visibility (ADR-0083).");
        group.MapPost("/{id:guid}/activate", Activate);
        group.MapPost("/{id:guid}/pause", Pause);
        group.MapPost("/{id:guid}/archive", Archive);
        group.MapPost("/{id:guid}/products", AssignProduct);
        group.MapGet("/{id:guid}/products", ListStorefrontProducts)
            .WithSummary("Products assigned to a storefront, with per-product currency readiness (priced in the storefront's currency?).");
        group.MapGet("/{id:guid}/products/{productId:guid}/readiness", ProductReadiness);
        group.MapPost("/{id:guid}/products/{productId:guid}/publish", PublishProduct);
        group.MapPost("/{id:guid}/products/{productId:guid}/unpublish", UnpublishProduct);

        // A product's storefronts (for the catalog editor): which stores it's assigned to, and whether it
        // carries a price in each store's currency (amber if not — it would be hidden there).
        app.MapGet("/admin/products/{productId:guid}/storefronts", ListProductStorefronts)
            .WithTags("Admin Storefronts")
            .RequireAuthorization(InternalClaimsAuth.AdminPolicy)
            .WithSummary("Storefronts a product is assigned to, with per-storefront currency readiness.");

        // Public (anon): the storefront app resolves its active storefront's currency/tax config
        // by canonical domain host (production) or by the PublicUrl path slug (local /{slug} demo).
        // Only stores the caller may see answer (ADR-0083): Public + Active, or a valid access token.
        var publicGroup = app.MapGroup("/storefronts").WithTags("Storefronts");
        publicGroup.MapGet("/public", GetPublicConfig)
            .WithSummary("A storefront's shopper-facing config; 403 + {storefrontId, name} for a password-protected store without its access token, 404 for a hidden one.");
        // Password gate (ADR-0083): the shopper's password for a Password store → an access token. Rate-limited by the
        // gateway's auth window (ADR-0081).
        publicGroup.MapPost("/{id:guid}/access", Unlock)
            .WithSummary("Exchange a password-protected storefront's access password for an expiring access token.");
        // The languages a storefront's UI can be set to (i18n_0) — a static vocabulary, anon-readable
        // so the storefront app and the admin language pickers share one source of truth.
        publicGroup.MapGet("/languages", GetSupportedLanguages);

        return app;
    }

    private static Ok<List<SupportedLanguageResponse>> GetSupportedLanguages() =>
        TypedResults.Ok(SupportedLanguages.All.Select(l => new SupportedLanguageResponse(l.Code, l.Label)).ToList());

    private static async Task<Results<Ok<PublicStorefrontResponse>, NotFound, ProblemHttpResult>> GetPublicConfig(
        string? host,
        string? slug,
        string? currency,
        HttpRequest request,
        CatalogDbContext db,
        StorefrontAccessSettings access,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) && string.IsNullOrWhiteSpace(slug) && string.IsNullOrWhiteSpace(currency))
        {
            return TypedResults.NotFound();
        }

        // Only live-ish storefronts can expose a public config; never Draft/Paused/Archived. Which of them THIS caller may
        // see is StorefrontAccessPolicy's call (ADR-0083): Public + Active, or a valid password / preview token.
        var candidates = await db.Storefronts.AsNoTracking()
            .Include(s => s.Domains)
            .Where(s => s.State == StorefrontState.Active || s.State == StorefrontState.Preview)
            .ToListAsync(cancellationToken);
        var grants = StorefrontAccessGate.Grants(request, access, clock);

        // Host, then slug: a store the caller may not see counts as no match there (a hidden store answers exactly like
        // an unknown one), but a PASSWORD store answers 403 with what its password page needs — its id and name.
        var byKey = new List<Storefront?>();
        if (!string.IsNullOrWhiteSpace(host))
        {
            var h = host.Trim();
            byKey.Add(candidates.FirstOrDefault(s => s.Domains.Any(d => string.Equals(d.Host, h, StringComparison.OrdinalIgnoreCase))));
        }

        if (!string.IsNullOrWhiteSpace(slug))
        {
            var sl = slug.Trim();
            byKey.Add(candidates.FirstOrDefault(x => string.Equals(PublicUrlSlug(x.PublicUrl), sl, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var match in byKey.OfType<Storefront>())
        {
            switch (StorefrontAccessGate.Evaluate(match, grants))
            {
                case StorefrontAccess.Open:
                    return TypedResults.Ok(ToPublicResponse(match));
                case StorefrontAccess.PasswordRequired:
                    return PasswordRequired(match);
            }
        }

        // The currency fallback only ever lands on a store the caller may see.
        if (!string.IsNullOrWhiteSpace(currency))
        {
            var c = currency.Trim();
            var byCurrency = candidates
                .Where(x => string.Equals(x.Currency, c, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(x => StorefrontAccessGate.Evaluate(x, grants) == StorefrontAccess.Open);
            if (byCurrency is not null)
            {
                return TypedResults.Ok(ToPublicResponse(byCurrency));
            }
        }

        return TypedResults.NotFound();
    }

    private static PublicStorefrontResponse ToPublicResponse(Storefront storefront) => new(
        storefront.Id, storefront.TenantId, storefront.Name, storefront.PublicUrl, storefront.Currency,
        storefront.TaxRegime, storefront.TaxRateBasisPoints, storefront.DefaultLanguage,
        // Theme rides on the (anon, uncached) public config so the storefront app can render per-store
        // CSS vars server-side. Null when unthemed → the app falls back to the default look.
        storefront.ThemeJson.Length > 0 ? ParseTheme(storefront.ThemeJson) : null,
        storefront.ShipToCountries,
        storefront.DiscountBasisPoints,
        // ADR-0083: only an Active, Public store may be indexed; a store opened by a token renders noindex.
        StorefrontAccessPolicy.Indexable(storefront.State, storefront.Visibility));

    // 403 problem+json for a password-protected store without its token: just what the password page needs.
    private static ProblemHttpResult PasswordRequired(Storefront storefront) => TypedResults.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "This storefront is password-protected.",
        detail: "Enter the storefront's access password to continue.",
        extensions: new Dictionary<string, object?>
        {
            ["storefrontId"] = storefront.Id,
            ["name"] = storefront.Name,
            ["storefrontAccess"] = (int)StorefrontAccess.PasswordRequired,
        });

    /// <summary>
    /// Password gate (ADR-0083): a password-protected Active store's access password → an access token the storefront
    /// keeps in an HttpOnly cookie. 404 for any other store (never reveals a hidden one), 401 for a wrong password, 503
    /// when this host has no token key. The gateway's auth window rate-limits this route per client (ADR-0081).
    /// </summary>
    private static async Task<Results<Ok<StorefrontAccessResponse>, NotFound, ProblemHttpResult>> Unlock(
        Guid id,
        StorefrontAccessRequest request,
        CatalogDbContext db,
        StorefrontAccessSettings access,
        StorefrontPasswordHasher hasher,
        TimeProvider clock,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || storefront.State != StorefrontState.Active
            || storefront.Visibility != StorefrontVisibility.Password || string.IsNullOrEmpty(storefront.AccessPasswordHash))
        {
            return TypedResults.NotFound();
        }

        if (access.Key is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Storefront passwords are not available.",
                detail: "This deployment has no StorefrontAccess:SigningKey, so no access token can be issued.");
        }

        if (!hasher.Verify(request.Password, storefront.AccessPasswordHash))
        {
            loggers.CreateLogger("ThreeCommerce.Catalog.Security").LogWarning(
                "Security: wrong access password for storefront {StorefrontId}", storefront.Id);
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized,
                title: "Wrong password.", detail: "That is not this storefront's access password.");
        }

        var expiresAt = clock.GetUtcNow().Add(access.PasswordTokenLifetime);
        var token = StorefrontAccessToken.Mint(access.Key, storefront.Id, StorefrontAccessKind.Password, expiresAt,
            StorefrontAccessToken.PasswordVersion(storefront.AccessPasswordHash));
        return TypedResults.Ok(new StorefrontAccessResponse(storefront.Id, token, expiresAt));
    }

    /// <summary>
    /// An operator's preview link (ADR-0083): a token that opens this Active or Preview store whatever its visibility, for
    /// <see cref="StorefrontAccessSettings.PreviewTokenLifetime"/>. The path goes to the storefront app's
    /// <c>/preview/storefront</c> route, which stores the token in a cookie and lands on the store.
    /// </summary>
    private static async Task<Results<Ok<StorefrontPreviewLinkResponse>, NotFound, ValidationProblem, ProblemHttpResult>> PreviewLink(
        Guid id,
        CatalogDbContext db,
        StorefrontAccessSettings access,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        if (storefront.State is not (StorefrontState.Active or StorefrontState.Preview))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["state"] = [$"Only an Active or Preview storefront can be previewed (this one is {storefront.State})."],
            });
        }

        if (access.Key is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Preview links are not available.",
                detail: "This deployment has no StorefrontAccess:SigningKey, so no access token can be issued.");
        }

        var expiresAt = clock.GetUtcNow().Add(access.PreviewTokenLifetime);
        var token = StorefrontAccessToken.Mint(access.Key, storefront.Id, StorefrontAccessKind.Preview, expiresAt);
        var landing = PublicUrlPath(storefront.PublicUrl);
        var path = $"/preview/storefront?token={Uri.EscapeDataString(token)}&to={Uri.EscapeDataString(landing)}";
        // Issuing a credential is audited like a mutation (same unit of work as the local audit entry).
        await audit.RecordAsync(user.Mutation(
            storefront.TenantId, "Storefront", storefront.Id.ToString(), "catalog.storefront.preview_link", storefront.Name), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(new StorefrontPreviewLinkResponse(storefront.Id, token, expiresAt, path));
    }

    // The path part of a storefront's PublicUrl ("http://localhost:3000/au" → "/au"), "/" when it has none.
    private static string PublicUrlPath(string publicUrl) =>
        Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && uri.AbsolutePath.Length > 1 ? uri.AbsolutePath : "/";

    // Turn a create/update request's theme dict into a JSON string for Storefront.SetTheme. Null (theme
    // omitted) leaves the current theme untouched; blank values are dropped (an operator clearing a field).
    private static string? ThemeJsonFrom(IReadOnlyDictionary<string, string>? theme)
    {
        if (theme is null)
        {
            return null;
        }

        var cleaned = theme
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        return JsonSerializer.Serialize(cleaned);
    }

    // Deserialize the stored theme JSON back into a token dict for admin editing / public exposure. The
    // stored value is always a validated object of string tokens (Storefront.SetTheme), so this is safe.
    private static IReadOnlyDictionary<string, string> ParseTheme(string themeJson) =>
        string.IsNullOrWhiteSpace(themeJson)
            ? new Dictionary<string, string>()
            : JsonSerializer.Deserialize<Dictionary<string, string>>(themeJson) ?? new Dictionary<string, string>();

    // Cost-assumption bps rates (phase 4). Same null-leaves-untouched convention as the theme. Values are
    // integer basis points; Storefront.SetCostAssumptions validates keys + the 0–10000 range.
    private static string? CostAssumptionsJsonFrom(IReadOnlyDictionary<string, int>? rates) =>
        rates is null ? null : JsonSerializer.Serialize(rates);

    private static IReadOnlyDictionary<string, int> ParseCostAssumptions(string json) =>
        string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, int>()
            : JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? new Dictionary<string, int>();

    // Last non-empty path segment of the PublicUrl, e.g. "http://localhost:3000/au" -> "au".
    private static string PublicUrlSlug(string publicUrl)
    {
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var path = uri.AbsolutePath.Trim('/');
        return path.Length == 0 ? string.Empty : path.Split('/')[^1];
    }

    private static async Task<Results<Ok<List<StorefrontResponse>>, ProblemHttpResult>> List(
        Guid? tenantId,
        ClaimsPrincipal user,
        CatalogDbContext db,
        CancellationToken cancellationToken)
    {
        // Audit D3 (ADR-0093): the caller's own tenant; a named other tenant only for platform staff.
        if (AdminTenant.Resolve(user, tenantId, out var tenant) is { } forbidden)
        {
            return forbidden;
        }

        var storefronts = await db.Storefronts.AsNoTracking()
            .Include(s => s.Domains)
            .Where(s => s.TenantId == tenant && s.State != StorefrontState.Archived)
            .OrderBy(s => s.Name)
            .Select(s => ToResponse(s))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(storefronts);
    }

    private static async Task<Results<Created<StorefrontResponse>, ValidationProblem, Conflict<string>, ProblemHttpResult>> Create(
        CreateStorefrontRequest request,
        CatalogDbContext db,
        StorefrontPasswordHasher hasher,
        IPublishEndpoint publisher,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (AdminTenant.Resolve(user, request.TenantId, out var tenantId) is { } forbidden)
        {
            return forbidden;
        }

        if (await db.Storefronts.AnyAsync(s => s.TenantId == tenantId && s.Name == request.Name.Trim(), cancellationToken))
        {
            return TypedResults.Conflict($"Storefront '{request.Name}' already exists for this tenant.");
        }

        var currencyError = await ValidateCurrencyAsync(db, tenantId, request.Currency, cancellationToken);
        if (currencyError is not null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Currency)] = [currencyError] });
        }

        try
        {
            var storefront = Storefront.Create(tenantId, request.Name, time.GetUtcNow());
            storefront.SetVisibility(request.Visibility, HashNewPassword(hasher, request.AccessPassword), time.GetUtcNow());
            storefront.ConfigureCommerce(request.PublicUrl ?? string.Empty, request.Currency ?? "EUR", request.TaxRegime, request.TaxRateBasisPoints, time.GetUtcNow());
            storefront.SetDiscount(request.DiscountBasisPoints, time.GetUtcNow());
            storefront.SetDefaultLanguage(request.DefaultLanguage, time.GetUtcNow());
            storefront.SetLedgerAccounts(request.ReceivableAccountCode, request.RevenueAccountCode, request.TaxAccountCode, time.GetUtcNow(), request.ShippingAccountCode);
            storefront.SetTheme(ThemeJsonFrom(request.Theme), time.GetUtcNow());
            storefront.SetCostAssumptions(CostAssumptionsJsonFrom(request.CostAssumptions), time.GetUtcNow());
            storefront.SetShipToCountries(request.ShipToCountries, time.GetUtcNow());
            storefront.SetTaxIdentity(request.TaxJurisdiction, request.SellerEstablishmentKey, time.GetUtcNow()); // ADR-0063 P2
            db.Storefronts.Add(storefront);
            await PublishConfigAsync(publisher, storefront, cancellationToken); // before Save so it lands in the outbox tx
            await audit.RecordAsync(user.Mutation(
                storefront.TenantId, "Storefront", storefront.Id.ToString(), "catalog.storefront.create", storefront.Name), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Created($"/admin/storefronts/{storefront.Id}", ToResponse(storefront));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [ex.Field ?? nameof(request.Name)] = [ex.Message] });
        }
    }


    // Clone an existing storefront into a fresh Draft/Private one: same currency/tax/language/theme +
    // product publications + navigation, but with auto-derived FRESH ledger account codes (the invariant
    // that keeps the clone's books separate — see Storefront.DuplicateFrom). Domains/PublicUrl/visibility/
    // state/password are deliberately NOT copied; the new store isn't activatable until a domain is added.
    private static async Task<Results<Created<StorefrontResponse>, NotFound, ValidationProblem, Conflict<string>>> Duplicate(
        Guid id,
        DuplicateStorefrontRequest request,
        CatalogDbContext db,
        IPublishEndpoint publisher,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var source = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (source is null || !AdminTenant.Owns(user, source.TenantId))
        {
            return TypedResults.NotFound();
        }

        if (await db.Storefronts.AnyAsync(s => s.TenantId == source.TenantId && s.Name == request.Name.Trim(), cancellationToken))
        {
            return TypedResults.Conflict($"Storefront '{request.Name}' already exists for this tenant.");
        }

        try
        {
            var now = time.GetUtcNow();
            var clone = Storefront.DuplicateFrom(source, request.Name, now);
            db.Storefronts.Add(clone);

            // Copy the source's product publications as fresh assignments (readiness is re-checked at
            // publish/activate — a source publication of an unpublishable product copies cleanly).
            var publications = await db.ProductPublications.AsNoTracking().Include(p => p.Variants)
                .Where(p => p.StorefrontId == source.Id).ToListAsync(cancellationToken);
            var productIds = publications.Select(p => p.ProductId).Distinct().ToList();
            var products = await db.Products.Include(p => p.Variants)
                .Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
            foreach (var pub in publications)
            {
                if (!products.TryGetValue(pub.ProductId, out var product))
                {
                    continue;
                }

                var clonedPublication = ProductPublication.Assign(clone.TenantId, clone.Id, product, now);
                clonedPublication.SetOverrides(pub.SlugOverride, pub.TitleOverride, pub.DescriptionOverride, pub.SeoTitle, pub.SeoDescription, now);
                clonedPublication.SetFulfillment(pub.FulfillmentSource, pub.CountryOfOrigin, pub.HarmonizedSystemCode, now);
                // Preserve the source's publication State (Published stays Published) + per-variant visibility.
                clonedPublication.CopyPublicationStateFrom(pub, now);
                db.ProductPublications.Add(clonedPublication);
                if (clonedPublication.State == PublicationState.Published)
                {
                    // ADR-0079: the clone sells what it publishes — tell Ordering (same outbox tx as the clone).
                    await publisher.Publish(ProductFacts.PublicationOf(clonedPublication), cancellationToken);
                }
            }

            // Copy the source's storefront navigation items (same categories, labels, ordering).
            var navigationItems = await db.StorefrontNavigationItems.AsNoTracking()
                .Where(n => n.StorefrontId == source.Id).ToListAsync(cancellationToken);
            foreach (var item in navigationItems)
            {
                db.StorefrontNavigationItems.Add(new StorefrontNavigationItem
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = clone.TenantId,
                    StorefrontId = clone.Id,
                    CategoryId = item.CategoryId,
                    Label = item.Label,
                    SortOrder = item.SortOrder,
                });
            }

            await PublishConfigAsync(publisher, clone, cancellationToken); // before Save so it lands in the outbox tx
            // Let services that keep per-storefront config react (Fulfillment clones the carrier accounts).
            await publisher.Publish(
                new StorefrontDuplicated(clone.TenantId, source.Id, clone.Id, clone.Name), cancellationToken);
            await audit.RecordAsync(user.Mutation(
                clone.TenantId, "Storefront", clone.Id.ToString(), "catalog.storefront.duplicate", clone.Name), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Created($"/admin/storefronts/{clone.Id}", ToResponse(clone));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Name)] = [ex.Message] });
        }
    }

    private static async Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem, Conflict<string>>> Update(
        Guid id,
        UpdateStorefrontRequest request,
        CatalogDbContext db,
        StorefrontPasswordHasher hasher,
        IPublishEndpoint publisher,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.Include(s => s.Domains).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        if (!string.Equals(storefront.Name, request.Name.Trim(), StringComparison.Ordinal) &&
            await db.Storefronts.AnyAsync(s => s.TenantId == storefront.TenantId && s.Name == request.Name.Trim(), cancellationToken))
        {
            return TypedResults.Conflict($"Storefront '{request.Name}' already exists for this tenant.");
        }

        var currencyError = await ValidateCurrencyAsync(db, storefront.TenantId, request.Currency, cancellationToken);
        if (currencyError is not null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Currency)] = [currencyError] });
        }

        try
        {
            var now = time.GetUtcNow();
            storefront.Rename(request.Name, now);
            storefront.SetVisibility(request.Visibility, HashNewPassword(hasher, request.AccessPassword), now); // null = keep the current password
            storefront.ConfigureCommerce(request.PublicUrl ?? string.Empty, request.Currency, request.TaxRegime, request.TaxRateBasisPoints, now);
            storefront.SetDiscount(request.DiscountBasisPoints, now); // null = leave as-is (older client can't wipe it)
            storefront.SetDefaultLanguage(request.DefaultLanguage, now); // null = leave as-is (language is not commerce)
            storefront.SetLedgerAccounts(request.ReceivableAccountCode, request.RevenueAccountCode, request.TaxAccountCode, now, request.ShippingAccountCode);
            storefront.SetTheme(ThemeJsonFrom(request.Theme), now); // null = leave the current theme as-is
            storefront.SetCostAssumptions(CostAssumptionsJsonFrom(request.CostAssumptions), now);
            storefront.SetShipToCountries(request.ShipToCountries, now); // null = leave as-is (older client can't wipe it)
            storefront.SetTaxIdentity(request.TaxJurisdiction, request.SellerEstablishmentKey, now); // null = leave as-is (ADR-0063 P2)
            await PublishConfigAsync(publisher, storefront, cancellationToken); // before Save so it lands in the outbox tx
            await audit.RecordAsync(user.Mutation(
                storefront.TenantId, "Storefront", storefront.Id.ToString(), "catalog.storefront.update", storefront.Name), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Ok(ToResponse(storefront));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [ex.Field ?? nameof(request.Name)] = [ex.Message] });
        }
    }

    private static async Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem>> AddDomain(
        Guid id,
        AddStorefrontDomainRequest request,
        CatalogDbContext db,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.Include(s => s.Domains).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        try
        {
            var newDomain = storefront.AddDomain(request.Host, request.Canonical, time.GetUtcNow());
            // A new client-keyed child added via a TRACKED parent's nav is inferred Modified by
            // DetectChanges (Guid PK is store-generated) → EF issues an UPDATE that affects 0 rows →
            // DbUpdateConcurrencyException. Add it through the context directly so it's marked Added.
            db.StorefrontDomains.Add(newDomain);
            await audit.RecordAsync(user.Mutation(
                storefront.TenantId, "Storefront", storefront.Id.ToString(), "catalog.storefront.domain_add", request.Host), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Ok(ToResponse(storefront));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Host)] = [ex.Message] });
        }
    }

    private static async Task<Results<Ok<StorefrontReadinessResponse>, NotFound>> Readiness(
        Guid id,
        ClaimsPrincipal user,
        CatalogDbContext db,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.AsNoTracking().Include(s => s.Domains).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        var result = storefront.CheckReadiness();
        return TypedResults.Ok(new StorefrontReadinessResponse(result.IsReady, result.MissingRequirements));
    }

    private static Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem>> Preview(Guid id, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user, TimeProvider time, CancellationToken cancellationToken) =>
        Transition(id, "preview", db, publisher, audit, user, s => s.MoveToPreview(time.GetUtcNow()), cancellationToken);

    private static async Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem>> Activate(
        Guid id, CatalogDbContext db, ProductTypeShippingPolicyService policySvc, IPublishEndpoint publisher,
        IAuditRecorder audit, ClaimsPrincipal user, TimeProvider time, CancellationToken cancellationToken)
    {
        var sf = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (sf is null || !AdminTenant.Owns(user, sf.TenantId))
        {
            return TypedResults.NotFound();
        }

        // Cross-service go-live signals (ADR-0042), read from the projected StorefrontServiceReadiness.
        var readiness = await db.StorefrontServiceReadiness.AsNoTracking()
            .SingleOrDefaultAsync(r => r.StorefrontId == id, cancellationToken);
        var hasPayment = readiness?.HasActivePaymentAccount ?? false;
        var hasCarrier = readiness?.HasActiveCarrier ?? false;

        // Does the store list a published product whose type requires shipping (per the tenant policy)?
        var policy = await policySvc.GetOrDefaultAsync(sf.TenantId, cancellationToken);
        var publishedTypes = await db.ProductPublications.AsNoTracking()
            .Where(p => p.StorefrontId == id && p.State == PublicationState.Published)
            .Join(db.Products.AsNoTracking(), pub => pub.ProductId, prod => prod.Id, (pub, prod) => prod.ProductType)
            .Distinct()
            .ToListAsync(cancellationToken);
        var requiresCarrier = publishedTypes.Any(policy.RequiresShipping);

        return await Transition(id, "activate", db, publisher, audit, user,
            s => s.Activate(time.GetUtcNow(), hasPayment, requiresCarrier, hasCarrier), cancellationToken);
    }

    private static Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem>> Pause(Guid id, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user, TimeProvider time, CancellationToken cancellationToken) =>
        Transition(id, "pause", db, publisher, audit, user, s => s.Pause(time.GetUtcNow()), cancellationToken);

    private static Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem>> Archive(Guid id, CatalogDbContext db, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user, TimeProvider time, CancellationToken cancellationToken) =>
        Transition(id, "archive", db, publisher, audit, user, s => s.Archive(time.GetUtcNow()), cancellationToken);

    private static async Task<Results<Ok<StorefrontResponse>, NotFound, ValidationProblem>> Transition(
        Guid id,
        string transitionName,
        CatalogDbContext db,
        IPublishEndpoint publisher,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        Action<Storefront> transition,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.Include(s => s.Domains).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        try
        {
            transition(storefront);
            await PublishConfigAsync(publisher, storefront, cancellationToken); // before Save so it lands in the outbox tx
            await audit.RecordAsync(user.Mutation(
                storefront.TenantId, "Storefront", storefront.Id.ToString(), $"catalog.storefront.{transitionName}", storefront.Name), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Ok(ToResponse(storefront));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["state"] = [ex.Message] });
        }
    }

    // The operator's new access password, hashed (Argon2id); null/blank = no new password (keep the current one).
    private static string? HashNewPassword(StorefrontPasswordHasher hasher, string? password) =>
        string.IsNullOrWhiteSpace(password) ? null : hasher.Hash(password);

    // Project the storefront's shopper-facing config to other services (ADR-0008), e.g. Ordering's tax.
    internal static Task PublishConfigAsync(IPublishEndpoint publisher, Storefront s, CancellationToken ct) =>
        publisher.Publish(new StorefrontConfigChanged(
            s.Id, s.TenantId, s.Name, s.Currency, s.TaxRateBasisPoints,
            s.State is StorefrontState.Active or StorefrontState.Preview,
            TaxInclusive: s.TaxRegime is StorefrontTaxRegime.AuGst or StorefrontTaxRegime.EuVat, // ADR-0038
            ReceivableAccountCode: s.ReceivableAccountCode,
            RevenueAccountCode: s.RevenueAccountCode,
            TaxAccountCode: s.TaxAccountCode,
            ShippingAccountCode: s.ShippingAccountCode,
            ShipToCountries: s.ShipToCountries.ToArray(),
            DiscountBps: s.DiscountBasisPoints,
            TaxJurisdiction: s.TaxJurisdiction, // ADR-0063 P2
            SellerEstablishmentKey: s.SellerEstablishmentKey,
            // ADR-0083: who may see (and buy from) the store, and the password version a password token must carry.
            Visibility: (int)s.Visibility,
            IsPreview: s.State == StorefrontState.Preview,
            AccessVersion: StorefrontAccessToken.PasswordVersion(s.AccessPasswordHash),
            AsOf: s.UpdatedAt), ct);

    private static async Task<Results<Created<ProductPublicationResponse>, NotFound, Conflict<string>, ValidationProblem>> AssignProduct(
        Guid id,
        AssignProductRequest request,
        ClaimsPrincipal user,
        CatalogDbContext db,
        IAuditRecorder audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        var product = await db.Products.Include(p => p.Variants).SingleOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (storefront is null || product is null || storefront.TenantId != product.TenantId
            || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        if (await db.ProductPublications.AnyAsync(p => p.StorefrontId == id && p.ProductId == request.ProductId, cancellationToken))
        {
            return TypedResults.Conflict("Product is already assigned to this storefront.");
        }

        try
        {
            var publication = ProductPublication.Assign(storefront.TenantId, id, product, time.GetUtcNow());
            publication.SetOverrides(request.SlugOverride, request.TitleOverride, request.DescriptionOverride, request.SeoTitle, request.SeoDescription, time.GetUtcNow());
            publication.SetFulfillment(request.FulfillmentSource, request.CountryOfOrigin, request.HarmonizedSystemCode, time.GetUtcNow());
            db.ProductPublications.Add(publication);
            await audit.RecordAsync(user.Mutation(
                storefront.TenantId, "ProductPublication", publication.Id.ToString(), "catalog.storefront.product.assign",
                $"product {product.Id} on storefront {id}"), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Created($"/admin/storefronts/{id}/products/{product.Id}", ToPublicationResponse(publication));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.ProductId)] = [ex.Message] });
        }
    }

    private static async Task<Results<Ok<ProductPublicationReadinessResponse>, NotFound>> ProductReadiness(
        Guid id,
        Guid productId,
        ClaimsPrincipal user,
        CatalogDbContext db,
        ProductTypeShippingPolicyService policySvc,
        CancellationToken cancellationToken)
    {
        var publication = await db.ProductPublications.AsNoTracking().Include(p => p.Variants)
            .SingleOrDefaultAsync(p => p.StorefrontId == id && p.ProductId == productId, cancellationToken);
        var product = await db.Products.AsNoTracking().Include(p => p.Variants).SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
        if (publication is null || product is null || !AdminTenant.Owns(user, publication.TenantId))
        {
            return TypedResults.NotFound();
        }

        var policy = await policySvc.GetOrDefaultAsync(product.TenantId, cancellationToken);
        var readiness = publication.CheckReadiness(product, policy.RequiresShipping(product.ProductType));
        return TypedResults.Ok(new ProductPublicationReadinessResponse(readiness.IsReady, readiness.MissingRequirements));
    }

    private static Task<Results<Ok<ProductPublicationResponse>, NotFound, ValidationProblem>> PublishProduct(
        Guid id, Guid productId, CatalogDbContext db, ProductTypeShippingPolicyService policySvc, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user, TimeProvider time, CancellationToken cancellationToken) =>
        ProductTransition(id, productId, "publish", db, policySvc, publisher, audit, user, (publication, product, requiresShipping) => publication.Publish(product, requiresShipping, time.GetUtcNow()), cancellationToken);

    private static Task<Results<Ok<ProductPublicationResponse>, NotFound, ValidationProblem>> UnpublishProduct(
        Guid id, Guid productId, CatalogDbContext db, ProductTypeShippingPolicyService policySvc, IPublishEndpoint publisher, IAuditRecorder audit, ClaimsPrincipal user, TimeProvider time, CancellationToken cancellationToken) =>
        ProductTransition(id, productId, "unpublish", db, policySvc, publisher, audit, user, (publication, _, _) => publication.Unpublish(time.GetUtcNow()), cancellationToken);

    private static async Task<Results<Ok<ProductPublicationResponse>, NotFound, ValidationProblem>> ProductTransition(
        Guid storefrontId,
        Guid productId,
        string transitionName,
        CatalogDbContext db,
        ProductTypeShippingPolicyService policySvc,
        IPublishEndpoint publisher,
        IAuditRecorder audit,
        ClaimsPrincipal user,
        Action<ProductPublication, Product, bool> transition,
        CancellationToken cancellationToken)
    {
        var publication = await db.ProductPublications.Include(p => p.Variants)
            .SingleOrDefaultAsync(p => p.StorefrontId == storefrontId && p.ProductId == productId, cancellationToken);
        var product = await db.Products.Include(p => p.Variants).SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
        if (publication is null || product is null || !AdminTenant.Owns(user, publication.TenantId))
        {
            return TypedResults.NotFound();
        }

        try
        {
            var policy = await policySvc.GetOrDefaultAsync(product.TenantId, cancellationToken);
            transition(publication, product, policy.RequiresShipping(product.ProductType));
            // ADR-0079: Ordering sells a product on a storefront only while it is published there — same outbox tx.
            await publisher.Publish(ProductFacts.PublicationOf(publication), cancellationToken);
            await audit.RecordAsync(user.Mutation(
                publication.TenantId, "ProductPublication", publication.Id.ToString(), $"catalog.product.{transitionName}", product.Title), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Ok(ToPublicationResponse(publication));
        }
        catch (CatalogRuleException ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [nameof(productId)] = [ex.Message] });
        }
    }

    // A product is priced for a currency iff EVERY variant resolves a price there — an explicit
    // per-currency VariantPrice, or the variant's own base currency. Mirrors the storefront's price
    // resolution (ProductsEndpoints): a variant with no price in the currency is hidden, so a product
    // that isn't fully priced would be (partly) invisible on that storefront.
    private static bool IsPricedForCurrency(Product product, string currency) =>
        product.Variants.Count > 0 && product.Variants.All(v =>
            string.Equals(v.Currency, currency, StringComparison.OrdinalIgnoreCase)
            || v.Prices.Any(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase)));

    // Keyset-paged (audit E12, ADR-0097): the storefront's publications in product-id order (ids are time-ordered
    // v7) — ?cursor=&limit= (default and max 200), the next cursor in X-Next-Cursor. Only the page's products (and
    // their variants/prices) are loaded, not the whole catalogue of a 10k-product store.
    private static async Task<Results<Ok<List<StorefrontProductResponse>>, NotFound>> ListStorefrontProducts(
        Guid id, string? cursor, int? limit, ClaimsPrincipal user, CatalogDbContext db, HttpResponse response, CancellationToken cancellationToken)
    {
        var storefront = await db.Storefronts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (storefront is null || !AdminTenant.Owns(user, storefront.TenantId))
        {
            return TypedResults.NotFound();
        }

        var page = await db.ProductPublications.AsNoTracking()
            .Where(p => p.TenantId == storefront.TenantId && p.StorefrontId == id)
            .PageAsync(p => p.ProductId, p => p.ProductId, descending: false, cursor, KeysetPaging.ClampLimit(limit, 200, 200), cancellationToken);
        KeysetPaging.WriteNextCursor(response, page.NextCursor);
        var productIds = page.Items.Select(p => p.ProductId).ToList();
        var products = await db.Products.AsNoTracking().Include(p => p.Variants).ThenInclude(v => v.Prices)
            .Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);

        var rows = page.Items
            .Select(pub =>
            {
                products.TryGetValue(pub.ProductId, out var product);
                return new StorefrontProductResponse(
                    pub.ProductId, product?.Title ?? "(unknown)", pub.State.ToString(), storefront.Currency,
                    product is not null && IsPricedForCurrency(product, storefront.Currency));
            })
            .ToList();
        return TypedResults.Ok(rows);
    }

    private static async Task<Results<Ok<List<ProductStorefrontResponse>>, NotFound>> ListProductStorefronts(
        Guid productId, ClaimsPrincipal user, CatalogDbContext db, CancellationToken cancellationToken)
    {
        var product = await db.Products.AsNoTracking().Include(p => p.Variants).ThenInclude(v => v.Prices)
            .SingleOrDefaultAsync(p => p.Id == productId, cancellationToken);
        if (product is null || !AdminTenant.Owns(user, product.TenantId))
        {
            return TypedResults.NotFound();
        }

        var publications = await db.ProductPublications.AsNoTracking()
            .Where(p => p.ProductId == productId).ToListAsync(cancellationToken);
        var storefrontIds = publications.Select(p => p.StorefrontId).ToList();
        var storefronts = await db.Storefronts.AsNoTracking()
            .Where(s => storefrontIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, cancellationToken);

        var rows = publications
            .Where(pub => storefronts.ContainsKey(pub.StorefrontId))
            .Select(pub =>
            {
                var s = storefronts[pub.StorefrontId];
                return new ProductStorefrontResponse(
                    s.Id, s.Name, s.Currency, s.State.ToString(), pub.State.ToString(),
                    IsPricedForCurrency(product, s.Currency));
            })
            .OrderBy(r => r.StorefrontName)
            .ToList();
        return TypedResults.Ok(rows);
    }

    private static ProductPublicationResponse ToPublicationResponse(ProductPublication publication) => new(
        publication.Id,
        publication.TenantId,
        publication.StorefrontId,
        publication.ProductId,
        publication.State,
        publication.SlugOverride,
        publication.TitleOverride,
        publication.SeoTitle,
        publication.SeoDescription,
        publication.FulfillmentSource,
        publication.CountryOfOrigin,
        publication.HarmonizedSystemCode,
        publication.Variants.Select(v => new ProductPublicationVariantResponse(v.VariantId, v.Visible, v.SkuOverride)).ToList(),
        publication.PublishedAt);

    /// <summary>
    /// Validates a storefront currency against the projected registry (currency_2). Enforced only once the
    /// registry has been projected for the tenant — an absent projection (fresh environment, or a tenant
    /// with no seeded registry) allows any code, so configuration is never blocked before the registry lands.
    /// Returns an error message when the code is registered-but-disabled or unknown, else null.
    /// </summary>
    private static async Task<string?> ValidateCurrencyAsync(CatalogDbContext db, Guid tenantId, string? currency, CancellationToken ct)
    {
        var code = (currency ?? string.Empty).Trim().ToUpperInvariant();
        if (code.Length == 0)
        {
            return null; // ConfigureCommerce normalizes/defaults an empty value
        }

        if (!await db.SupportedCurrencies.AnyAsync(c => c.TenantId == tenantId, ct))
        {
            return null; // registry not projected yet → don't block
        }

        var enabled = await db.SupportedCurrencies.AnyAsync(c => c.TenantId == tenantId && c.Code == code && c.Enabled, ct);
        return enabled ? null : $"Currency '{code}' is not a registered, enabled currency. Add or enable it under Currencies first.";
    }

    private static StorefrontResponse ToResponse(Storefront storefront) => new(
        storefront.Id,
        storefront.TenantId,
        storefront.Name,
        storefront.State,
        storefront.Visibility,
        storefront.PublicUrl,
        storefront.Currency,
        storefront.TaxRegime,
        storefront.TaxRateBasisPoints,
        storefront.DiscountBasisPoints,
        storefront.DefaultLanguage,
        storefront.ReceivableAccountCode,
        storefront.RevenueAccountCode,
        storefront.TaxAccountCode,
        storefront.ShippingAccountCode,
        ParseTheme(storefront.ThemeJson),
        ParseCostAssumptions(storefront.CostAssumptionsJson),
        storefront.Domains.Select(d => new StorefrontDomainResponse(d.Id, d.Host, d.Canonical)).ToList(),
        storefront.ShipToCountries.ToList(),
        storefront.CreatedAt,
        storefront.UpdatedAt,
        storefront.ActivatedAt,
        storefront.DuplicatedFromStorefrontId,
        storefront.TaxJurisdiction,
        storefront.SellerEstablishmentKey,
        !string.IsNullOrEmpty(storefront.AccessPasswordHash));
}

public sealed record CreateStorefrontRequest(
    [property: Required] Guid TenantId,
    [property: Required, StringLength(120, MinimumLength = 2)] string Name,
    StorefrontVisibility Visibility,
    // ADR-0083: the access password of a Password store, in PLAINTEXT over TLS — Catalog hashes it (Argon2id). Required
    // for Visibility = Password; ignored otherwise. (Replaces the old client-supplied "accessPasswordHash".)
    [property: StringLength(200, MinimumLength = 8)] string? AccessPassword = null,
    string? PublicUrl = null,
    string? Currency = "EUR",
    StorefrontTaxRegime TaxRegime = StorefrontTaxRegime.None,
    int TaxRateBasisPoints = 0,
    // Storefront-wide discount in basis points (0–10000; 0 = none). Omit → no discount.
    [property: Range(0, 10000)] int? DiscountBasisPoints = null,
    // BCP-47 default UI language (i18n_0); omit → "en". Independent of Currency/TaxRegime.
    [property: StringLength(16, MinimumLength = 2)] string? DefaultLanguage = null,
    // Per-storefront ledger accounts (phase 2); omit → auto-derived from the storefront id.
    [property: StringLength(80)] string? ReceivableAccountCode = null,
    [property: StringLength(80)] string? RevenueAccountCode = null,
    [property: StringLength(80)] string? TaxAccountCode = null,
    [property: StringLength(80)] string? ShippingAccountCode = null,
    // Per-storefront theme tokens (mt5_6); omit → unthemed. Validated + sanitized by Storefront.SetTheme.
    IReadOnlyDictionary<string, string>? Theme = null,
    // Per-storefront cost-assumption bps (phase 4); omit → none. Validated by Storefront.SetCostAssumptions.
    IReadOnlyDictionary<string, int>? CostAssumptions = null,
    // Ship-to allowlist (ISO 3166-1 alpha-2); omit/empty → ships worldwide.
    IReadOnlyList<string>? ShipToCountries = null,
    // ADR-0063 P2: place of taxation (ISO country + optional region, e.g. AU, US-CA); omit → not configured.
    [property: StringLength(6)] string? TaxJurisdiction = null,
    // ADR-0063 P2: key of the seller establishment (Entity) this storefront sells from; omit → not bound.
    [property: StringLength(40)] string? SellerEstablishmentKey = null);

public sealed record UpdateStorefrontRequest(
    [property: Required, StringLength(120, MinimumLength = 2)] string Name,
    StorefrontVisibility Visibility,
    // ADR-0083: a NEW access password (plaintext over TLS; hashed with Argon2id). Null keeps the current one — needed
    // only when switching to Password visibility or changing the password.
    [property: StringLength(200, MinimumLength = 8)] string? AccessPassword,
    string? PublicUrl,
    [property: Required, StringLength(3, MinimumLength = 3)] string Currency,
    StorefrontTaxRegime TaxRegime,
    int TaxRateBasisPoints,
    // Storefront-wide discount in basis points (0–10000; 0 = none). Optional: null → the storefront keeps
    // its current discount (an older admin client that doesn't send the field can't wipe it).
    [property: Range(0, 10000)] int? DiscountBasisPoints = null,
    // Optional: omitted → the storefront keeps its current language (a currency/tax edit never resets it).
    [property: StringLength(16, MinimumLength = 2)] string? DefaultLanguage = null,
    // Per-storefront ledger accounts (phase 2); omit any → re-derived from the storefront id.
    [property: StringLength(80)] string? ReceivableAccountCode = null,
    [property: StringLength(80)] string? RevenueAccountCode = null,
    [property: StringLength(80)] string? TaxAccountCode = null,
    [property: StringLength(80)] string? ShippingAccountCode = null,
    // Per-storefront theme tokens (mt5_6); omit → the storefront keeps its current theme. Sanitized server-side.
    IReadOnlyDictionary<string, string>? Theme = null,
    // Per-storefront cost-assumption bps (phase 4); omit → keeps current. Validated by Storefront.SetCostAssumptions.
    IReadOnlyDictionary<string, int>? CostAssumptions = null,
    // Optional: null → the storefront keeps its current ship-to allowlist; [] → clears it (worldwide).
    IReadOnlyList<string>? ShipToCountries = null,
    // ADR-0063 P2. Optional: null → keeps the current value; "" → clears it.
    [property: StringLength(6)] string? TaxJurisdiction = null,
    [property: StringLength(40)] string? SellerEstablishmentKey = null);

public sealed record DuplicateStorefrontRequest(
    [property: Required, StringLength(120, MinimumLength = 2)] string Name);

public sealed record AddStorefrontDomainRequest(
    [property: Required, StringLength(253, MinimumLength = 3)] string Host,
    bool Canonical);

public sealed record StorefrontResponse(
    Guid Id,
    Guid TenantId,
    string Name,
    StorefrontState State,
    StorefrontVisibility Visibility,
    string PublicUrl,
    string Currency,
    StorefrontTaxRegime TaxRegime,
    int TaxRateBasisPoints,
    int DiscountBasisPoints,
    string DefaultLanguage,
    string ReceivableAccountCode,
    string RevenueAccountCode,
    string TaxAccountCode,
    string ShippingAccountCode,
    IReadOnlyDictionary<string, string> Theme,
    IReadOnlyDictionary<string, int> CostAssumptions,
    IReadOnlyList<StorefrontDomainResponse> Domains,
    IReadOnlyList<string> ShipToCountries,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ActivatedAt,
    // Read-only: the storefront this one was duplicated from (set by POST /{id}/duplicate), null otherwise. No
    // create/update request carries it, so it can't be set or changed through the admin API.
    Guid? DuplicatedFromStorefrontId = null,
    // ADR-0063 P2: place of taxation and seller-establishment binding ('' = not configured).
    string TaxJurisdiction = "",
    string SellerEstablishmentKey = "",
    // ADR-0083: whether a Password store has its access password set (the hash itself never leaves Catalog).
    bool HasAccessPassword = false);

public sealed record StorefrontDomainResponse(Guid Id, string Host, bool Canonical);

// Minimal, anon-safe public view of a storefront's shopper-facing config (currency + tax + language).
// Id/TenantId are non-secret identifiers the storefront forwards at checkout for order attribution.
// DefaultLanguage is the storefront's UI language before any per-session shopper override (i18n_0).
public sealed record PublicStorefrontResponse(
    Guid Id,
    Guid TenantId,
    string Name,
    string PublicUrl,
    string Currency,
    StorefrontTaxRegime TaxRegime,
    int TaxRateBasisPoints,
    string DefaultLanguage,
    // Sanitized per-storefront theme tokens (mt5_6), or null when unthemed → the app renders the default look.
    IReadOnlyDictionary<string, string>? Theme,
    // Ship-to allowlist (ISO 3166-1 alpha-2); empty = worldwide. The storefront app filters its checkout
    // country picker to these and the checkout API rejects a ship-to country outside the list.
    IReadOnlyList<string> ShipToCountries,
    // Storefront-wide discount in basis points (0–10000; 0 = none). The storefront app shows it as its own
    // line in the cart/checkout summary (shown == charged); checkout deducts it from the items' subtotal.
    int DiscountBasisPoints,
    // ADR-0083: true only for an Active, Public store. A store reached with an access token (password / preview) is
    // false — the storefront app renders it noindex and leaves it out of the sitemap and robots.txt.
    bool Indexable = false);

// ADR-0083 password gate.
public sealed record StorefrontAccessRequest([property: Required, StringLength(200, MinimumLength = 1)] string Password);

// The access token for the storefront app's per-store HttpOnly cookie, and when it (and so the cookie) expires.
public sealed record StorefrontAccessResponse(Guid StorefrontId, string Token, DateTimeOffset ExpiresAt);

// An operator's preview link: the token, its expiry, and the storefront-app path that stores it and lands on the store.
public sealed record StorefrontPreviewLinkResponse(Guid StorefrontId, string Token, DateTimeOffset ExpiresAt, string Path);

// The languages a storefront's UI can be set to (i18n_0). Label is an endonym ("中文"), not a translation.
public sealed record SupportedLanguageResponse(string Code, string Label);

public sealed record StorefrontReadinessResponse(bool IsReady, IReadOnlyList<string> MissingRequirements);

public sealed record AssignProductRequest(
    [property: Required] Guid ProductId,
    string? SlugOverride,
    string? TitleOverride,
    string? DescriptionOverride,
    string? SeoTitle,
    string? SeoDescription,
    FulfilmentType FulfillmentSource,
    string? CountryOfOrigin,
    string? HarmonizedSystemCode);

public sealed record ProductPublicationResponse(
    Guid Id,
    Guid TenantId,
    Guid StorefrontId,
    Guid ProductId,
    PublicationState State,
    string? SlugOverride,
    string? TitleOverride,
    string? SeoTitle,
    string? SeoDescription,
    FulfilmentType FulfillmentSource,
    string? CountryOfOrigin,
    string? HarmonizedSystemCode,
    IReadOnlyList<ProductPublicationVariantResponse> Variants,
    DateTimeOffset? PublishedAt);

public sealed record ProductPublicationVariantResponse(Guid VariantId, bool Visible, string? SkuOverride);

public sealed record ProductPublicationReadinessResponse(bool IsReady, IReadOnlyList<string> MissingRequirements);
// Products on a storefront, with whether the product is priced in the storefront's currency (else hidden).
public sealed record StorefrontProductResponse(Guid ProductId, string Title, string State, string StorefrontCurrency, bool CurrencyReady);
// Storefronts a product is on, with whether it's priced in that store's currency (else amber/hidden).
public sealed record ProductStorefrontResponse(Guid StorefrontId, string StorefrontName, string Currency, string StorefrontState, string PublicationState, bool CurrencyReady);
