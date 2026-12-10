using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// renewal_usage_tax_2026_10_11 (ADR-0063 P4): subscription renewals and metered usage charges post the tax a
/// checkout of the same amount in the same storefront would have posted. Before this both posted tax 0, so on an
/// inclusive store (AU GST / EU VAT) the whole charge landed in <c>revenue.store-{id}</c> and output tax was
/// under-reported. Pinned end to end: the subscription snapshots its tax TERMS at purchase (Ordering →
/// <see cref="SubscriptionRequested"/>), Payments projects the storefront's RATE from
/// <see cref="StorefrontConfigChanged"/>, and the renewal entry splits net + tax with the gross unchanged.
/// Exclusive (US-style) regimes ADD the tax on top of the renewal / usage charge, exactly as checkout adds it to the
/// first period (owner decision 2026-10-15, option A, renewal_usage_tax_exclusive_decision), and the cart preview
/// reports it (<c>TaxAdded</c>) so the storefront says "+ tax".
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class RenewalUsageTaxTests(Phase3Fixture fixture)
{
    private static readonly Guid TenantId = new("00000000-0000-0000-0000-000000000001");

    private sealed record CheckoutResponseDto(
        Guid OrderId, string? ClientSecret, long NetMinor, long DiscountMinor, long ShippingMinor, long TaxMinor,
        long GrossMinor, string Currency, string? Message);

    private static string Rev(Guid s) => $"revenue.store-{s:N}";
    private static string Tax(Guid s) => $"tax.store-{s:N}";

    [Fact]
    public async Task An_AU_GST_renewal_posts_net_revenue_and_GST_to_the_stores_accounts_with_the_gross_unchanged()
    {
        // The full path: checkout on an inclusive 10% store → OrderStatusConsumer snapshots the terms →
        // Payments' subscription → renewal posts exactly the GST the first period's checkout extracted.
        const string currency = "RTA";
        var store = await StoreAsync(currency, bps: 1000, inclusive: true);
        var productId = await fixture.SeedRecurringProductAsync(2_200, currency);

        var order = await SubscribeAsync(store, productId, "gst-renew@example.com");
        Assert.Equal(2_200, order.GrossMinor); // inclusive: the shelf price IS the charge
        Assert.Equal(200, order.TaxMinor);     // checkout extracted A$2.00 GST

        var subscription = await SubscriptionOfAsync(order.OrderId);
        Assert.True(subscription.TaxInclusive); // terms snapshotted at purchase
        Assert.False(subscription.TaxExempt);

        var lines = await RenewAndReadAsync(subscription);

        Assert.Equal(2_000, Credit(lines, Rev(store)));   // net revenue (was 2200: the defect)
        Assert.Equal(200, Credit(lines, Tax(store)));     // GST == what checkout extracted on the same amount
        Assert.Equal(2_200, CashDebits(lines));           // the customer was charged the same gross
        AssertWellFormed(lines, currency);
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task An_OSS_subscription_renews_at_its_destinations_rate_through_the_whole_path()
    {
        // ADR-0063 § 16, OSS renewals (owner decision 2026-11-06). A German store (19 %, inclusive) in a currency that
        // cannot measure the EUR threshold sells cross-border to France, so checkout taxes it under OSS at France's 20 %.
        // OrderStatusConsumer snapshots the LINE's scheme + destination, Payments stores them, and the renewal takes
        // France's rate on the charge date — not the store's 19 % (which would book 192).
        const string currency = "RTV";
        var store = await StoreAsync(currency, bps: 1_900, inclusive: true, jurisdiction: "DE");
        var productId = await fixture.SeedRecurringProductAsync(1_200, currency);

        var order = await SubscribeAsync(store, productId, "oss-renew@example.com", shipTo: "FR");
        Assert.Equal((1_200L, 200L), (order.GrossMinor, order.TaxMinor)); // checkout: FR 20 % contained

        var subscription = await SubscriptionOfAsync(order.OrderId);
        Assert.Equal((ThreeCommerce.BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Oss, "FR"), (subscription.TaxScheme, subscription.TaxDestinationCountry));

        var lines = await RenewAndReadAsync(subscription);

        // FR 20 %: the same VAT checkout charged, not DE's 192 — on France's own OSS account (ADR-0063 § 16), none on the store's.
        Assert.Equal((0L, 200L), (Credit(lines, Tax(store)), Credit(lines, Tax(store) + ".oss.FR")));
        var checkoutSale = await EntryLinesAsync(order.OrderId.ToString());
        Assert.Equal((0L, 200L), (Credit(checkoutSale, Tax(store)), Credit(checkoutSale, Tax(store) + ".oss.FR"))); // checkout too
        Assert.Equal(1_000, Credit(lines, Rev(store)));
        Assert.Equal(1_200, CashDebits(lines));           // the gross never moves
        AssertWellFormed(lines, currency);
        Assert.Equal(0, await fixture.TrialBalanceAsync());

        // Refunds reverse from the same account: the order in two halves, the renewal by its charge reference — France's
        // OSS account nets to exactly zero (ADR-0063 § 16, per-destination OSS tax accounts).
        foreach (var (amount, charge) in new[] { (600L, (string?)null), (600L, null), (1_200L, $"renew-{subscription.Id}-2") })
        {
            await fixture.PublishAsync(new RefundRequested(Guid.CreateVersion7(), order.OrderId, amount, "oss refund", "test", charge));
        }

        await WaitAsync(async () =>
        {
            using var scope = fixture.Payments.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var oss = await db.JournalLines.AsNoTracking().Where(l => l.AccountCode == Tax(store) + ".oss.FR").ToListAsync();
            return oss.Count == 5 && oss.Sum(l => l.CreditMinor - l.DebitMinor) == 0;
        }, "France's OSS account did not net to zero after the refunds");
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task A_domestic_cross_border_subscription_renews_under_OSS_once_the_seller_crosses_the_threshold_and_counts()
    {
        // ADR-0063 § 16, OSS threshold crossing. A German EUR store (19 %, inclusive) sold a subscription to France while
        // the seller (a fresh tenant: its running total is its own) was under the threshold: Domestic, German VAT. The
        // seller then goes over (a prior-year row, published as Ordering publishes every row). The renewal is re-decided
        // against Payments' copy of the total: France's 20 %, scheme Oss. And the renewal itself counts: Ordering adds a
        // row keyed by the renewal's reference and Payments' copy gets it too.
        var seller = Guid.CreateVersion7();
        var store = await StoreAsync("EUR", bps: 1_900, inclusive: true, jurisdiction: "DE");
        var (order, productId) = await SeedOrderAsync(seller, store, "DE", "FR");
        Subscription subscription;
        using (var scope = fixture.Payments.Services.CreateScope())
        {
            subscription = await scope.ServiceProvider.GetRequiredService<SubscriptionService>().StartAsync(new SubscriptionRequested(
                seller, order, "threshold-renew@example.com", productId, null, BillingPeriod.Monthly, 1_190, "EUR", store, true, false,
                1, ThreeCommerce.BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Domestic, "FR"), default);
        }

        await fixture.PublishAsync(new EuDistanceSaleRecorded(
            seller, Guid.CreateVersion7(), "", "DE", "AT", DateTimeOffset.UtcNow.Year - 1, "EUR", EuOssTaxStrategy.ThresholdMinorEur + 1,
            DateTimeOffset.UtcNow));
        await WaitAsync(async () => (await CopiesAsync(seller)).Count == 1, "The prior-year row never reached Payments' copy");

        var lines = await RenewAndReadAsync(subscription);

        // FR 20 % contained in 1190 (was 190: German VAT after the crossing) — and, as an OSS supply, on France's own OSS
        // account, none on the store's (ADR-0063 § 16, per-destination OSS tax accounts: the posting reads the PINNED
        // destination, not only the subscription's scheme).
        Assert.Equal((0L, 198L), (Credit(lines, Tax(store)), Credit(lines, Tax(store) + ".oss.FR")));
        Assert.Equal(992, Credit(lines, Rev(store)));
        Assert.Equal(1_190, CashDebits(lines));           // the gross never moves on an inclusive store
        AssertWellFormed(lines, "EUR");
        Assert.Equal(0, await fixture.TrialBalanceAsync());

        var reference = $"renew-{subscription.Id}-2";
        using (var scope = fixture.Payments.Services.CreateScope())
        {
            var payment = await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Payments.AsNoTracking()
                .SingleAsync(p => p.ChargeReference == reference);
            Assert.Equal((198L, "FR:198"), (payment.TaxMinor, payment.OssTax));
        }

        // Negative control: the same sale by a seller still under the threshold renews Domestic — German VAT on the store's
        // own account, nothing on an OSS account.
        var underSeller = Guid.CreateVersion7();
        var underStore = await StoreAsync("EUR", bps: 1_900, inclusive: true, jurisdiction: "DE");
        var (underOrder, underProduct) = await SeedOrderAsync(underSeller, underStore, "DE", "FR");
        Subscription under;
        using (var scope = fixture.Payments.Services.CreateScope())
        {
            under = await scope.ServiceProvider.GetRequiredService<SubscriptionService>().StartAsync(new SubscriptionRequested(
                underSeller, underOrder, "threshold-renew@example.com", underProduct, null, BillingPeriod.Monthly, 1_190, "EUR", underStore,
                true, false, 1, ThreeCommerce.BuildingBlocks.Contracts.Tax.Facts.TaxScheme.Domestic, "FR"), default);
        }

        var underLines = await RenewAndReadAsync(under);
        Assert.Equal(190, Credit(underLines, Tax(underStore)));
        Assert.DoesNotContain(underLines, l => l.AccountCode.Contains(".oss.", StringComparison.Ordinal));

        // The renewal's refund (by its charge reference) takes France's VAT back from France's account: it nets to zero and
        // the store's own tax account is never touched.
        await fixture.PublishAsync(new RefundRequested(Guid.CreateVersion7(), order, 1_190, "threshold oss refund", "test", reference));
        await WaitAsync(async () =>
        {
            using var scope = fixture.Payments.Services.CreateScope();
            var tax = await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().JournalLines.AsNoTracking()
                .Where(l => l.AccountCode.StartsWith(Tax(store))).ToListAsync();
            return tax.Count(l => l.AccountCode == Tax(store) + ".oss.FR") == 2
                && tax.Where(l => l.AccountCode == Tax(store) + ".oss.FR").Sum(l => l.CreditMinor - l.DebitMinor) == 0
                && tax.All(l => l.AccountCode != Tax(store));
        }, "France's OSS account did not net to zero after the re-decided renewal's refund");
        Assert.Equal(0, await fixture.TrialBalanceAsync());
        await WaitAsync(async () =>
        {
            using var scope = fixture.Ordering.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().EuDistanceSales.AsNoTracking()
                .AnyAsync(s => s.OrderId == order && s.SourceReference == reference && s.DestinationCountry == "FR" && s.NetMinor == 992);
        }, "The renewal never counted toward Ordering's running total");
        await WaitAsync(async () => (await CopiesAsync(seller)).Any(c => c.SourceReference == reference && c.NetMinor == 992),
            "The renewal's row never reached Payments' copy");
    }

    /// <summary>Payments' copy of <paramref name="tenantId"/>'s running total.</summary>
    private async Task<List<EuDistanceSaleCopy>> CopiesAsync(Guid tenantId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().EuDistanceSaleCopies.AsNoTracking()
            .Where(c => c.TenantId == tenantId).ToListAsync();
    }

    /// <summary>A confirmed order of <paramref name="tenantId"/>'s, with one subscription line supplied into <paramref name="destination"/>.</summary>
    private async Task<(Guid OrderId, Guid ProductId)> SeedOrderAsync(Guid tenantId, Guid store, string jurisdiction, string destination)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var productId = Guid.CreateVersion7();
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            PublicOrderNumber = Random.Shared.NextInt64(1_000_000, long.MaxValue),
            TenantId = tenantId,
            StorefrontId = store,
            Email = "threshold-renew@example.com",
            Status = OrderStatus.Confirmed,
            Currency = "EUR",
            ShipName = "N",
            ShipLine1 = "1 Rue",
            ShipCity = "Paris",
            ShipPostcode = "75001",
            ShipCountry = destination,
            TaxScheme = ThreeCommerce.Ordering.Domain.TaxScheme.Domestic,
            TaxInclusive = true,
            TaxJurisdiction = jurisdiction,
            TaxDestinationCountry = destination,
            Lines =
            [
                new OrderLine
                {
                    ProductId = productId, Title = "Plan", Quantity = 1, UnitPriceMinor = 1_190, TaxableBaseMinor = 1_000,
                    TaxDestinationCountry = destination, BillingMode = BillingMode.Recurring, BillingPeriod = BillingPeriod.Monthly,
                },
            ],
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return (order.Id, productId);
    }

    [Fact]
    public async Task An_EU_VAT_renewal_extracts_VAT_the_same_way()
    {
        const string currency = "RTE";
        var store = await StoreAsync(currency, bps: 2100, inclusive: true); // NL 21%
        var subscription = await StartAsync(store, currency, priceMinor: 1_999, taxInclusive: true);

        var lines = await RenewAndReadAsync(subscription);

        Assert.Equal(347, Credit(lines, Tax(store)));     // 1999 × 2100 / 12100 = 346.94 → 347
        Assert.Equal(1_652, Credit(lines, Rev(store)));
        Assert.Equal(1_999, CashDebits(lines));
        AssertWellFormed(lines, currency);
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task A_renewal_uses_the_rate_in_force_at_the_charge_not_the_rate_at_purchase()
    {
        // Rates change by law and each period is a new supply: the subscription snapshots its TERMS, not its rate.
        const string currency = "RTR";
        var store = await StoreAsync(currency, bps: 1000, inclusive: true);
        var subscription = await StartAsync(store, currency, priceMinor: 2_200, taxInclusive: true);
        await StoreAsync(currency, bps: 1500, inclusive: true, storefrontId: store); // the rate rises to 15%

        var lines = await RenewAndReadAsync(subscription);

        Assert.Equal(287, Credit(lines, Tax(store)));     // 2200 × 1500 / 11500 = 286.96 → 287
        Assert.Equal(1_913, Credit(lines, Rev(store)));
        Assert.Equal(2_200, CashDebits(lines));
    }

    [Fact]
    public async Task A_destination_exempt_subscription_renews_without_tax()
    {
        // The ship rule that exempted the line at checkout (ProductShipRule, ChargeDestinationTax = false for the
        // ship-to) is snapshotted, so its renewals stay exempt — never a tax the first period did not carry.
        const string currency = "RTX";
        var store = await StoreAsync(currency, bps: 1000, inclusive: true);
        var productId = await fixture.SeedRecurringProductAsync(2_200, currency);
        await ExemptForGermanyAsync(productId);

        var order = await SubscribeAsync(store, productId, "exempt-renew@example.com");
        Assert.Equal(0, order.TaxMinor);
        var subscription = await SubscriptionOfAsync(order.OrderId);
        Assert.True(subscription.TaxExempt);

        var lines = await RenewAndReadAsync(subscription);

        Assert.DoesNotContain(lines, l => l.AccountCode == Tax(store));
        Assert.Equal(2_200, Credit(lines, Rev(store)));
        AssertWellFormed(lines, currency);
    }

    [Fact]
    public async Task A_zero_rate_store_renews_with_no_tax_line()
    {
        const string currency = "RTZ";
        var store = await StoreAsync(currency, bps: 0, inclusive: true);
        var subscription = await StartAsync(store, currency, priceMinor: 1_500, taxInclusive: true);

        var lines = await RenewAndReadAsync(subscription);

        Assert.DoesNotContain(lines, l => l.AccountCode == Tax(store)); // ck_line_one_side: no zero line
        Assert.Equal(1_500, Credit(lines, Rev(store)));
        AssertWellFormed(lines, currency);
    }

    [Fact]
    public async Task A_US_style_exclusive_renewal_charges_the_price_plus_checkouts_tax_and_posts_net_and_tax()
    {
        // Owner decision 2026-10-15 (option A): checkout ADDS tax on an exclusive store, and so does every renewal —
        // the full path: checkout on an 8.25% exclusive store → terms snapshotted → the renewal charges price + the
        // same tax the first period's checkout added, books the price as net and the tax to the store's account.
        const string currency = "RTU";
        var store = await StoreAsync(currency, bps: 825, inclusive: false);
        var productId = await fixture.SeedRecurringProductAsync(1_000, currency);

        var order = await SubscribeAsync(store, productId, "us-renew@example.com");
        Assert.Equal(83, order.TaxMinor);        // checkout ADDED 82.5 → 83 (half away from zero)
        Assert.Equal(1_083, order.GrossMinor);

        var subscription = await SubscriptionOfAsync(order.OrderId);
        Assert.False(subscription.TaxInclusive);

        var lines = await RenewAndReadAsync(subscription);

        Assert.Equal(1_083, CashDebits(lines));                // charged price + tax, == the first period
        Assert.Equal(1_000, Credit(lines, Rev(store)));        // net revenue = the price
        Assert.Equal(order.TaxMinor, Credit(lines, Tax(store))); // the tax == what checkout added
        Assert.Equal(1_083, (await RenewalRowAsync(subscription.Id, 2)).AmountMinor); // the period history
        AssertWellFormed(lines, currency);
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task An_exclusive_destination_exempt_or_zero_rate_renewal_adds_nothing()
    {
        // Exempt at purchase (snapshotted) and a 0% exclusive store renew at the bare price with no tax line.
        const string currency = "RTN";
        var store = await StoreAsync(currency, bps: 825, inclusive: false);
        var zeroStore = await StoreAsync(currency, bps: 0, inclusive: false);
        var exempt = await StartAsync(store, currency, priceMinor: 1_000, taxInclusive: false, taxExempt: true);
        var zero = await StartAsync(zeroStore, currency, priceMinor: 1_000, taxInclusive: false);

        var exemptLines = await RenewAndReadAsync(exempt);
        var zeroLines = await RenewAndReadAsync(zero);

        Assert.Equal(1_000, CashDebits(exemptLines));
        Assert.DoesNotContain(exemptLines, l => l.AccountCode == Tax(store));
        Assert.Equal(1_000, CashDebits(zeroLines));
        Assert.DoesNotContain(zeroLines, l => l.AccountCode == Tax(zeroStore));
        AssertWellFormed(exemptLines, currency);
        AssertWellFormed(zeroLines, currency);
    }

    [Fact]
    public async Task Two_exclusive_storefronts_sharing_a_currency_each_add_their_own_rate()
    {
        const string currency = "RTW";
        var texas = await StoreAsync(currency, bps: 825, inclusive: false);
        var nyc = await StoreAsync(currency, bps: 888, inclusive: false);
        var a = await StartAsync(texas, currency, priceMinor: 1_000, taxInclusive: false);
        var b = await StartAsync(nyc, currency, priceMinor: 1_000, taxInclusive: false);

        var aLines = await RenewAndReadAsync(a);
        var bLines = await RenewAndReadAsync(b);

        Assert.Equal(1_083, CashDebits(aLines));
        Assert.Equal(83, Credit(aLines, Tax(texas)));
        Assert.Equal(1_089, CashDebits(bLines));               // 88.8 → 89
        Assert.Equal(89, Credit(bLines, Tax(nyc)));
        Assert.DoesNotContain(aLines, l => l.AccountCode.Contains($"{nyc:N}", StringComparison.Ordinal));
        Assert.DoesNotContain(bLines, l => l.AccountCode.Contains($"{texas:N}", StringComparison.Ordinal));
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task A_usage_overage_charge_on_an_exclusive_store_adds_the_tax()
    {
        const string currency = "RTP";
        var store = await StoreAsync(currency, bps: 825, inclusive: false);
        var reference = $"overage-{Guid.NewGuid():N}";

        await fixture.PublishAsync(new UsageOverageCharge(
            TenantId, "meter@example.com", MeterType.Token, OverageQuantity: 20, ChargeMinor: 1_000, currency, reference, store));

        var lines = await EntryLinesAsync(reference);
        Assert.Equal(1_083, CashDebits(lines)); // charged amount + tax
        Assert.Equal(1_000, Credit(lines, Rev(store)));
        Assert.Equal(83, Credit(lines, Tax(store)));
        AssertWellFormed(lines, currency);
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task A_usage_auto_load_charge_on_an_exclusive_store_adds_the_tax()
    {
        const string currency = "RTQ";
        var store = await StoreAsync(currency, bps: 600, inclusive: false);
        var reference = $"autoload-{Guid.NewGuid():N}";

        await SavedCardSeed.AddCardAsync(fixture.Payments.Services, TenantId, "meter@example.com"); // auto top-ups charge the default card
        await fixture.PublishAsync(new UsageAutoLoadCharge(
            TenantId, "meter@example.com", MeterType.Token, ReloadQuantity: 100, ChargeMinor: 1_999, currency, reference, store));

        var lines = await EntryLinesAsync(reference);
        Assert.Equal(2_119, CashDebits(lines)); // 1999 + 119.94 → 120
        Assert.Equal(1_999, Credit(lines, Rev(store)));
        Assert.Equal(120, Credit(lines, Tax(store)));
        AssertWellFormed(lines, currency);
    }

    [Fact]
    public async Task The_cart_preview_says_plus_tax_only_where_the_renewal_adds_it()
    {
        // The "renews at x" preview is told whether tax goes on top (CartRenewalResponse.TaxAdded): an exclusive
        // store with a rate → yes; an inclusive store (the amount IS the charge) and a 0% store → no; and a line
        // destination-exempt for the shopper's known ship-to → no (it will renew untaxed).
        const string currency = "RTC";
        var exclusive = await StoreAsync(currency, bps: 825, inclusive: false);
        var inclusive = await StoreAsync(currency, bps: 1000, inclusive: true);
        var zero = await StoreAsync(currency, bps: 0, inclusive: false);
        var productId = await fixture.SeedRecurringProductAsync(1_000, currency);
        await ExemptForGermanyAsync(productId);

        Assert.True(await PreviewTaxAddedAsync(exclusive, productId, shipTo: null));
        Assert.True(await PreviewTaxAddedAsync(exclusive, productId, shipTo: "US"));
        Assert.False(await PreviewTaxAddedAsync(exclusive, productId, shipTo: "DE")); // exempt there
        Assert.False(await PreviewTaxAddedAsync(inclusive, productId, shipTo: null));
        Assert.False(await PreviewTaxAddedAsync(zero, productId, shipTo: null));
    }

    [Fact]
    public async Task Two_storefronts_sharing_a_currency_each_book_their_own_tax()
    {
        // Multi-storefront: one currency, two stores at different rates — each renewal's tax lands on its OWN
        // store's tax account at its OWN rate, never the other's (storefront-scoped tax, ADR-0055).
        const string currency = "RTM";
        var gst = await StoreAsync(currency, bps: 1000, inclusive: true);
        var zero = await StoreAsync(currency, bps: 0, inclusive: true);
        var gstSub = await StartAsync(gst, currency, priceMinor: 2_200, taxInclusive: true);
        var zeroSub = await StartAsync(zero, currency, priceMinor: 2_200, taxInclusive: true);

        var gstLines = await RenewAndReadAsync(gstSub);
        var zeroLines = await RenewAndReadAsync(zeroSub);

        Assert.Equal(200, Credit(gstLines, Tax(gst)));
        Assert.DoesNotContain(gstLines, l => l.AccountCode.Contains($"{zero:N}", StringComparison.Ordinal));
        Assert.DoesNotContain(zeroLines, l => l.AccountCode == Tax(zero));
        Assert.DoesNotContain(zeroLines, l => l.AccountCode.Contains($"{gst:N}", StringComparison.Ordinal));
        Assert.Equal(2_200, Credit(zeroLines, Rev(zero)));
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task A_usage_overage_charge_on_an_inclusive_store_posts_net_and_tax()
    {
        const string currency = "RTO";
        var store = await StoreAsync(currency, bps: 1000, inclusive: true);
        var reference = $"overage-{Guid.NewGuid():N}";

        await fixture.PublishAsync(new UsageOverageCharge(
            TenantId, "meter@example.com", MeterType.Token, OverageQuantity: 20, ChargeMinor: 1_100, currency, reference, store));

        var lines = await EntryLinesAsync(reference);
        Assert.Equal(100, Credit(lines, Tax(store)));
        Assert.Equal(1_000, Credit(lines, Rev(store)));
        Assert.Equal(1_100, CashDebits(lines)); // gross charged unchanged
        AssertWellFormed(lines, currency);
    }

    [Fact]
    public async Task A_usage_auto_load_charge_on_an_inclusive_store_posts_net_and_tax()
    {
        const string currency = "RTL";
        var store = await StoreAsync(currency, bps: 2000, inclusive: true);
        var reference = $"autoload-{Guid.NewGuid():N}";

        await SavedCardSeed.AddCardAsync(fixture.Payments.Services, TenantId, "meter@example.com"); // auto top-ups charge the default card
        await fixture.PublishAsync(new UsageAutoLoadCharge(
            TenantId, "meter@example.com", MeterType.Token, ReloadQuantity: 100, ChargeMinor: 1_200, currency, reference, store));

        var lines = await EntryLinesAsync(reference);
        Assert.Equal(200, Credit(lines, Tax(store)));
        Assert.Equal(1_000, Credit(lines, Rev(store)));
        AssertWellFormed(lines, currency);
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    private static long Credit(IEnumerable<JournalLine> lines, string account) =>
        lines.Where(l => l.AccountCode == account).Sum(l => l.CreditMinor);

    // The charge settles into the store's per-provider cash account (whichever provider the host resolves).
    private static long CashDebits(IEnumerable<JournalLine> lines) =>
        lines.Where(l => l.AccountCode.StartsWith("cash.", StringComparison.Ordinal)).Sum(l => l.DebitMinor);

    private static void AssertWellFormed(IReadOnlyCollection<JournalLine> lines, string currency)
    {
        Assert.Equal(lines.Sum(l => l.DebitMinor), lines.Sum(l => l.CreditMinor));         // balanced
        Assert.All(lines, l => Assert.Equal(currency, l.Currency));                          // every line has Currency
        Assert.All(lines, l => Assert.True((l.DebitMinor > 0) ^ (l.CreditMinor > 0)));      // ck_line_one_side
        Assert.DoesNotContain(lines, l => Accounts.IsSharedCode(l.AccountCode));            // ADR-0045 attribution
    }

    /// <summary>A live storefront projected into BOTH Ordering (checkout tax) and Payments (ledger codes + rate).</summary>
    private async Task<Guid> StoreAsync(string currency, int bps, bool inclusive, Guid? storefrontId = null, string? jurisdiction = null)
    {
        var id = storefrontId ?? Guid.CreateVersion7();
        await fixture.PublishAsync(new StorefrontConfigChanged(
            id, TenantId, $"Tax Store {currency}", currency, bps, IsLive: true, TaxInclusive: inclusive,
            ReceivableAccountCode: $"receivable.store-{id:N}", RevenueAccountCode: Rev(id), TaxAccountCode: Tax(id),
            ShippingAccountCode: $"shipping.store-{id:N}", TaxJurisdiction: jurisdiction ?? "", Visibility: 4));
        await WaitAsync(async () =>
        {
            using var ordering = fixture.Ordering.Services.CreateScope();
            var copy = await ordering.ServiceProvider.GetRequiredService<OrderingDbContext>().StorefrontTaxCopies.AsNoTracking()
                .SingleOrDefaultAsync(c => c.StorefrontId == id);
            using var payments = fixture.Payments.Services.CreateScope();
            var accounts = await payments.ServiceProvider.GetRequiredService<PaymentsDbContext>().StorefrontLedgerAccounts.AsNoTracking()
                .SingleOrDefaultAsync(a => a.StorefrontId == id);
            return copy is { IsLive: true } && copy.TaxRateBasisPoints == bps && copy.TaxInclusive == inclusive
                && (jurisdiction is null || copy.TaxJurisdiction == jurisdiction)
                && accounts is not null && accounts.TaxRateBasisPoints == bps && accounts.TaxInclusive == inclusive;
        }, $"Storefront {id} did not project its tax terms");
        return id;
    }

    private async Task<Subscription> StartAsync(Guid store, string currency, long priceMinor, bool taxInclusive, bool taxExempt = false)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SubscriptionService>().StartAsync(new SubscriptionRequested(
            TenantId, Guid.CreateVersion7(), "renewal-tax@example.com", Guid.CreateVersion7(), null, BillingPeriod.Monthly,
            priceMinor, currency, store, taxInclusive, taxExempt), default);
    }

    private async Task<SubscriptionRenewal> RenewalRowAsync(Guid subscriptionId, int sequence)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().SubscriptionRenewals.AsNoTracking()
            .SingleAsync(r => r.SubscriptionId == subscriptionId && r.Sequence == sequence);
    }

    private sealed record CartSummaryDto(long SubtotalMinor, List<CartRenewalDto>? Renewals = null);

    private sealed record CartRenewalDto(int BillingPeriod, long AmountMinor, bool TaxAdded);

    /// <summary>A fresh cart (own client = own cookie) holding the recurring product, previewed on <paramref name="store"/>.</summary>
    private async Task<bool> PreviewTaxAddedAsync(Guid store, Guid productId, string? shipTo)
    {
        using var client = fixture.Ordering.CreateClient();
        client.DefaultRequestHeaders.Add("X-3C-Storefront-Id", store.ToString());
        (await client.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        var query = $"/cart/summary?storefrontId={store}" + (shipTo is null ? "" : $"&shipToCountry={shipTo}");
        var summary = (await client.GetFromJsonAsync<CartSummaryDto>(query))!;
        var renewal = Assert.Single(summary.Renewals ?? []);
        Assert.Equal(1_000, renewal.AmountMinor); // the amount itself never changes — only whether tax goes on top
        return renewal.TaxAdded;
    }

    private async Task<List<JournalLine>> RenewAndReadAsync(Subscription subscription)
    {
        using (var scope = fixture.Payments.Services.CreateScope())
        {
            var renewed = await scope.ServiceProvider.GetRequiredService<SubscriptionService>()
                .RenewAsync(subscription.TenantId, subscription.Id, default);
            Assert.NotNull(renewed);
            Assert.NotEqual(SubscriptionStatus.PastDue, renewed!.Status);
        }

        return await EntryLinesAsync($"renew-{subscription.Id}-2");
    }

    private async Task<List<JournalLine>> EntryLinesAsync(string reference)
    {
        List<JournalLine> lines = [];
        await WaitAsync(async () =>
        {
            using var scope = fixture.Payments.Services.CreateScope();
            var entry = await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().JournalEntries
                .AsNoTracking().Include(e => e.Lines).SingleOrDefaultAsync(e => e.Reference == reference);
            lines = entry?.Lines.ToList() ?? [];
            return entry is not null;
        }, $"No ledger entry posted for {reference}");
        return lines;
    }

    private async Task<Subscription> SubscriptionOfAsync(Guid orderId)
    {
        Subscription? subscription = null;
        await WaitAsync(async () =>
        {
            using var scope = fixture.Payments.Services.CreateScope();
            subscription = await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Subscriptions
                .AsNoTracking().FirstOrDefaultAsync(s => s.OrderId == orderId);
            return subscription is not null;
        }, $"Subscription for order {orderId} was never set up");
        return subscription!;
    }

    private async Task ExemptForGermanyAsync(Guid productId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var copy = await db.ProductCopies.SingleAsync(p => p.ProductId == productId);
        copy.ShipRules = [new ProductShipRule("DE", ChargeDestinationTax: false, ShippingCovered: false)];
        await db.SaveChangesAsync();
    }

    /// <summary>A verified member with a stored instrument buys the subscription; the payment then settles.</summary>
    private async Task<CheckoutResponseDto> SubscribeAsync(Guid storefrontId, Guid productId, string email, string shipTo = "DE")
    {
        using var client = fixture.Ordering.CreateClient();
        client.DefaultRequestHeaders.Add("X-3C-Storefront-Id", storefrontId.ToString());
        client.DefaultRequestHeaders.Add(
            InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(Guid.NewGuid(), "customer", email, emailVerified: true));

        (await client.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        var response = await client.PostAsJsonAsync("/checkout", new
        {
            email,
            shippingAddress = new { name = "M", line1 = "1 St", city = "Berlin", postcode = "10115", country = shipTo },
            savedPaymentMethodId = Guid.NewGuid(),
        });
        response.EnsureSuccessStatusCode();
        var order = (await response.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;

        await WaitAsync(async () =>
        {
            using var scope = fixture.Ordering.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            return await db.CheckoutStates.AsNoTracking().AnyAsync(x => x.CorrelationId == order.OrderId);
        }, $"Checkout saga for {order.OrderId} did not start");

        using var payments = fixture.Payments.CreateClient();
        (await payments.PostAsync(
            $"/dev/simulate-payment/pi_fake_{order.OrderId:N}?amountMinor={order.GrossMinor}", null))
            .EnsureSuccessStatusCode();
        return order;
    }

    private static async Task WaitAsync(Func<Task<bool>> settled, string what)
    {
        await Eventually.UntilAsync(
            settled,
            () => new TimeoutException($"{what}."),
            interval: TimeSpan.FromMilliseconds(250));
    }
}
