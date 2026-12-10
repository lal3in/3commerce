using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>ADR-0059: an order's currency is its storefront's currency (ADR-0038 storefront ↔ currency 1:1).</summary>
public class CheckoutGateTests
{
    private static StorefrontTaxCopy Store(string currency) =>
        new() { StorefrontId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Currency = currency, IsLive = true };

    [Fact]
    public void A_cart_in_the_storefront_currency_passes() =>
        Assert.Null(CheckoutGate.MismatchedCurrency(["AUD", "aud"], Store("AUD")));

    [Fact]
    public void A_cart_in_another_currency_reports_that_currency() =>
        Assert.Equal("EUR", CheckoutGate.MismatchedCurrency(["EUR"], Store("AUD")));

    // ---- ADR-0072: WHICH storefront, and whether it may sell at all (audit A2, money F17 / security F-N) ----

    private static readonly Guid Synthetic = Guid.Parse("00000000-0000-0000-0000-000000000101");
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");

    [Fact]
    public void A_real_gateway_storefront_wins_over_a_disagreeing_client_hint()
    {
        Guid gateway = Guid.CreateVersion7(), client = Guid.CreateVersion7();
        Assert.Equal(gateway, CheckoutGate.ChooseStorefrontId(gateway, client, Synthetic));
        Assert.Equal(gateway, CheckoutGate.ChooseStorefrontId(gateway, null, Synthetic));
    }

    [Fact]
    public void The_client_hint_is_used_only_when_the_gateway_resolved_no_real_store()
    {
        var client = Guid.CreateVersion7();
        Assert.Equal(client, CheckoutGate.ChooseStorefrontId(Synthetic, client, Synthetic));
        Assert.Equal(client, CheckoutGate.ChooseStorefrontId(null, client, Synthetic));
    }

    [Fact]
    public void No_real_store_anywhere_is_no_store_context()
    {
        Assert.Null(CheckoutGate.ChooseStorefrontId(null, null, Synthetic));
        Assert.Null(CheckoutGate.ChooseStorefrontId(Synthetic, null, Synthetic));
        Assert.Null(CheckoutGate.ChooseStorefrontId(Synthetic, Synthetic, Synthetic));
    }

    [Fact]
    public void A_live_storefront_of_the_tenant_is_admitted() =>
        Assert.Equal(CheckoutBlock.None, CheckoutGate.StorefrontRefusal(Owned("EUR", live: true), Tenant, previewProof: false, passwordProof: false));

    [Fact]
    public void An_unknown_storefront_is_refused_never_untaxed() =>
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(null, Tenant, previewProof: false, passwordProof: false));

    [Fact]
    public void Another_tenants_storefront_is_refused_like_an_unknown_one() =>
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(Owned("EUR", live: true), Guid.CreateVersion7(), previewProof: false, passwordProof: false));

    [Fact]
    public void A_storefront_with_no_currency_is_refused() =>
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(Owned(" ", live: true), Tenant, previewProof: false, passwordProof: false));

    [Fact]
    public void A_storefront_that_is_not_live_is_not_open() =>
        Assert.Equal(CheckoutBlock.StorefrontNotOpen, CheckoutGate.StorefrontRefusal(Owned("EUR", live: false), Tenant, previewProof: false, passwordProof: false));

    [Fact]
    public void Every_storefront_refusal_has_a_shopper_facing_sentence()
    {
        Assert.Equal("This storefront is not available for checkout.", CheckoutGate.StorefrontRefusalMessage(CheckoutBlock.UnknownStorefront));
        Assert.Equal("This storefront is not currently open for orders.", CheckoutGate.StorefrontRefusalMessage(CheckoutBlock.StorefrontNotOpen));
        Assert.StartsWith("A storefront is required", CheckoutGate.StorefrontRefusalMessage(CheckoutBlock.StorefrontRequired));
    }

    private static StorefrontTaxCopy Owned(string currency, bool live) =>
        new() { StorefrontId = Guid.CreateVersion7(), TenantId = Tenant, Currency = currency, IsLive = live };

    // ---- ADR-0083: storefront visibility (audit B4, security F-M, plan D5) ----

    private static StorefrontTaxCopy Visible(StorefrontVisibility visibility, bool preview = false, bool live = true) =>
        new()
        {
            StorefrontId = Guid.CreateVersion7(),
            TenantId = Tenant,
            Currency = "EUR",
            IsLive = live,
            Visibility = visibility,
            IsPreview = preview,
            AccessVersion = visibility == StorefrontVisibility.Password ? "abc" : "",
        };

    [Fact]
    public void A_public_active_store_needs_no_token() =>
        Assert.Equal(CheckoutBlock.None, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Public), Tenant, false, false));

    [Theory]
    [InlineData(StorefrontVisibility.Private)]
    [InlineData(StorefrontVisibility.InviteOnly)]
    public void A_private_or_invite_only_store_answers_like_an_unknown_one(StorefrontVisibility visibility)
    {
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(Visible(visibility), Tenant, false, false));
        // A password token is no key to a private store; only an operator's preview token is.
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(Visible(visibility), Tenant, false, true));
        Assert.Equal(CheckoutBlock.None, CheckoutGate.StorefrontRefusal(Visible(visibility), Tenant, true, false));
    }

    [Fact]
    public void A_password_store_needs_the_shoppers_access_token()
    {
        Assert.Equal(CheckoutBlock.StorefrontAccessRequired, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Password), Tenant, false, false));
        Assert.Equal(CheckoutBlock.None, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Password), Tenant, false, true));
        Assert.Equal(CheckoutBlock.None, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Password), Tenant, true, false));
        Assert.StartsWith("This storefront is password-protected", CheckoutGate.StorefrontRefusalMessage(CheckoutBlock.StorefrontAccessRequired));
    }

    [Fact]
    public void A_preview_store_opens_only_to_a_preview_token_whatever_its_visibility()
    {
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Public, preview: true), Tenant, false, false));
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Password, preview: true), Tenant, false, true));
        Assert.Equal(CheckoutBlock.None, CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Public, preview: true), Tenant, true, false));
    }

    [Fact]
    public void A_hidden_store_is_refused_before_its_live_state_is_revealed() =>
        Assert.Equal(CheckoutBlock.UnknownStorefront,
            CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Private, live: false), Tenant, false, false));

    [Fact]
    public void A_preview_token_does_not_open_another_tenants_store() =>
        Assert.Equal(CheckoutBlock.UnknownStorefront,
            CheckoutGate.StorefrontRefusal(Visible(StorefrontVisibility.Public), Guid.CreateVersion7(), true, true));

    [Fact]
    public void The_message_names_both_currencies_and_the_remedy() =>
        Assert.Equal(
            "Cart is in EUR; this store sells in AUD — empty the cart to shop here.",
            CheckoutGate.CurrencyMismatchMessage("eur", "AUD"));
}
