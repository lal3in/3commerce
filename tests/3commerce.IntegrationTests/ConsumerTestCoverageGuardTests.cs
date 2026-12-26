using System.Text.RegularExpressions;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Unit-lane guard (audit E15): every MassTransit consumer and saga state machine in <c>src/</c> and <c>tools/</c> has a
/// test. A consumer passes when a test source names it; otherwise it must be listed in <see cref="CoveredThrough"/> — a
/// test that drives it end to end through a real host and the bus (the file must exist and contain the given evidence,
/// e.g. the message it publishes) — or in <see cref="Exempt"/> with the reason it needs none. A NEW consumer with
/// neither fails the build: write its test (or say here why it needs none).
/// </summary>
public sealed class ConsumerTestCoverageGuardTests
{
    /// <summary>Consumers exercised end to end by a test that doesn't name them: (test file — a path suffix when the name is ambiguous —, evidence it contains, how).</summary>
    private static readonly Dictionary<string, (string File, string Evidence, string How)> CoveredThrough = new(StringComparer.Ordinal)
    {
        ["AuditEntryRecordedConsumer"] = ("AuditTimelineProjectionTests.cs", "AuditEntryRecorded", "real Audit host projects published entries"),
        ["CartShippingQuoteConsumer"] = ("ShippingQuoteCheckoutTests.cs", "/cart/shipping-quotes", "Ordering asks the real Fulfillment host for quotes"),
        ["ShippingQuoteResolutionConsumer"] = ("ShippingQuoteCheckoutTests.cs", "selectedShippingQuoteId", "checkout resolves the chosen quote on the real Fulfillment host"),
        ["CurrencyProjectionConsumer"] = ("ReadModelVersioningTests.cs", "CurrencyChanged", "Catalog's copy, in and out of order"),
        ["ProductTypeShippingPolicyChangedConsumer"] = ("ReadModelVersioningTests.cs", "ProductTypeShippingPolicyChanged", "Ordering's copy, in and out of order"),
        ["EntitlementEmailChangedConsumer"] = ("EmailKeyedMeSurfaceTests.cs", "UserEmailChanged", "each email-keyed /me surface follows the change"),
        ["PaymentsEmailChangedConsumer"] = ("EmailKeyedMeSurfaceTests.cs", "UserEmailChanged", "each email-keyed /me surface follows the change"),
        ["UsageEmailChangedConsumer"] = ("EmailKeyedMeSurfaceTests.cs", "UserEmailChanged", "each email-keyed /me surface follows the change"),
        ["EntitlementIssuingConsumer"] = ("DigitalFulfilmentTests.cs", "OrderConfirmed", "a confirmed digital order issues its entitlement"),
        ["EuDistanceSaleCopyConsumer"] = ("RenewalUsageTaxTests.cs", "EuDistanceSaleRecorded", "Payments' running-total copy decides the renewal's scheme"),
        ["PingRequestedConsumer"] = ("SpineTests.cs", "PingRequested", "the phase-1 ping/pong spine"),
        ["ProductCopyConsumer"] = ("StorefrontTaxProjectionTests.cs", "ProductUpserted", "Ordering's product copy"),
        ["ProductPublicationChangedConsumer"] = ("ProductSellabilityCheckoutTests.cs", "ProductPublicationChanged", "checkout refuses an unpublished product"),
        ["ProductStatusChangedConsumer"] = ("ProductSellabilityCheckoutTests.cs", "ProductStatusChanged", "checkout refuses an inactive product"),
        ["RepublishProductFactsConsumer"] = ("ProductSellabilityCheckoutTests.cs", "republish-facts", "the batched republish endpoint"),
        ["SupplierApprovalChangedConsumer"] = ("ProductSellabilityCheckoutTests.cs", "SupplierApprovalChanged", "Ordering's approval copy gates the offer"),
        ["SupplierApprovalConsumer"] = ("CheckoutOfferGateParityTests.cs", "SupplierApprovalChanged", "Catalog's approval copy gates listing"),
        ["PromotionChangedConsumer"] = ("PromotionProjectionTests.cs", "PromotionChanged", "Ordering's promotion copy"),
        ["RestockRequestedConsumer"] = ("RestockTests.cs", "RestockRequested", "restock through the bus"),
        ["RmaDispositionSetConsumer"] = ("MoneyFlowTests.cs", "RmaDispositionSet", "the disposition values the returned goods"),
        ["RmaStateMachine"] = ("RmaSagaTests.cs", "RefundIssued", "the RMA saga end to end"),
        ["ShippingLabelPurchasedConsumer"] = ("ShipmentPackageTests.cs", "ShippingLabelPurchased", "a bought label books the carrier-cost accrual"),
        ["StockReservationConsumer"] = ("StockReservationTests.cs", "OutOfStock", "checkout's hold on the real Fulfillment host"),
        ["StockReservationReleaseConsumer"] = ("StockReservationTests.cs", "gives_its_stock_back", "a cancelled checkout releases its hold"),
        ["StorefrontCarrierReadinessConsumer"] = ("StorefrontGoLiveReadinessTests.cs", "StorefrontCarrierReadinessChanged", "go-live readiness"),
        ["StorefrontPaymentReadinessConsumer"] = ("StorefrontGoLiveReadinessTests.cs", "StorefrontPaymentReadinessChanged", "go-live readiness"),
        ["StorefrontLedgerConfigConsumer"] = ("MoneyFlowTests.cs", "StorefrontConfigChanged", "per-store ledger accounts"),
        ["SupplierWarehouseChangedConsumer"] = ("WarehouseCollectAndDeliverTests.cs", "SupplierWarehouseChanged", "collect-at-warehouse"),
        ["UsageAutoLoadChargeConsumer"] = ("UsageChargeRevenueTests.cs", "UsageAutoLoadCharge", "the auto-load charge books revenue"),
        ["UsageOverageChargeConsumer"] = ("UsageChargeRevenueTests.cs", "UsageOverageCharge", "the overage charge books revenue"),
        // One-line delegates to UsageService; the behaviour is tested on the method they call.
        ["UsageBalanceChargeSettledConsumer"] = ("Usage/tests/UsageChargeFeedbackTests.cs", "ApplySettledAsync", "delegates to UsageService.ApplySettledAsync"),
        ["UsageBalanceAutoLoadSkippedConsumer"] = ("Usage/tests/UsageAutoLoadSavedCardTests.cs", "ApplySkippedAsync", "delegates to UsageService.ApplySkippedAsync"),
        ["UsageBalancePaymentMethodReadyConsumer"] = ("Usage/tests/UsageAutoLoadSavedCardTests.cs", "ApplyPaymentMethodReadyAsync", "delegates to UsageService.ApplyPaymentMethodReadyAsync"),
    };

    /// <summary>Consumers that need no test of their own, with the reason. Keep this short.</summary>
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal);

    private static readonly Regex ConsumerClass = new(
        @"\bclass\s+(?<name>\w+)\b[^{;]*?(?:IConsumer<|MassTransitStateMachine<)", RegexOptions.Compiled | RegexOptions.Singleline);

    [Fact]
    public void Every_consumer_and_saga_has_a_test()
    {
        var root = RepoRoot();
        var consumers = Sources(root, test: false)
            .SelectMany(f => ConsumerClass.Matches(File.ReadAllText(f)).Select(m => m.Groups["name"].Value))
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(consumers.Count > 50, $"found only {consumers.Count} consumers — the scan is broken");

        var self = Path.GetFileName(ThisFile());
        var tests = Sources(root, test: true)
            .Where(f => Path.GetFileName(f) is not "ConsumerEndpointNameTests.cs" && Path.GetFileName(f) != self)
            .ToDictionary(f => f, File.ReadAllText);

        var missing = new List<string>();
        foreach (var consumer in consumers.Order(StringComparer.Ordinal))
        {
            var named = new Regex($@"\b{consumer}\b");
            if (tests.Values.Any(t => named.IsMatch(t)))
            {
                Assert.False(CoveredThrough.ContainsKey(consumer) || Exempt.ContainsKey(consumer),
                    $"{consumer} is named in a test now — remove its CoveredThrough/Exempt entry");
                continue;
            }

            if (CoveredThrough.TryGetValue(consumer, out var via))
            {
                var file = tests.Keys.FirstOrDefault(f => f.Replace('\\', '/').EndsWith("/" + via.File, StringComparison.Ordinal));
                Assert.True(file is not null, $"{consumer}: covering test {via.File} not found");
                Assert.True(tests[file!].Contains(via.Evidence, StringComparison.Ordinal),
                    $"{consumer}: {via.File} no longer contains '{via.Evidence}' — is it still covered ({via.How})?");
                continue;
            }

            if (!Exempt.ContainsKey(consumer))
            {
                missing.Add(consumer);
            }
        }

        Assert.True(missing.Count == 0,
            "Consumers with no test (name them in a test, or list them in CoveredThrough / Exempt with the reason): "
            + string.Join(", ", missing));

        var stale = CoveredThrough.Keys.Concat(Exempt.Keys).Where(k => !consumers.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "Entries for consumers that no longer exist: " + string.Join(", ", stale));
    }

    private static IEnumerable<string> Sources(string root, bool test)
    {
        var sep = Path.DirectorySeparatorChar;
        return new[] { "src", "tools", "tests" }
            .Select(d => Path.Combine(root, d))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .Where(f => IsTest(root, f) == test);
    }

    private static bool IsTest(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
        return relative.StartsWith("tests/", StringComparison.Ordinal) || relative.Contains("/tests/", StringComparison.Ordinal);
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "3commerce.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("3commerce.sln not found above the test output");
    }
}
