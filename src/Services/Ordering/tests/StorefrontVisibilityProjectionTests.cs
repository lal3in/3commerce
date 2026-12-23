using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure.Projections;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// ADR-0083: Ordering's storefront copy learns who may buy there from <see cref="StorefrontConfigChanged"/> — failing
/// closed for a message older than the visibility fields, and never letting an older snapshot overwrite a newer one.
/// </summary>
public class StorefrontVisibilityProjectionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private static StorefrontConfigChanged Message(int? visibility, DateTimeOffset? asOf, bool preview = false, string? version = null) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), "Store", "EUR", 1000, IsLive: true,
            Visibility: visibility, IsPreview: preview, AccessVersion: version, AsOf: asOf);

    [Fact]
    public void Visibility_preview_and_access_version_are_projected()
    {
        var copy = new StorefrontTaxCopy { StorefrontId = Guid.CreateVersion7(), Currency = "EUR" };
        StorefrontConfigConsumer.Apply(copy, Message(2, T0, preview: true, version: "0123456789abcdef"));
        Assert.Equal(StorefrontVisibility.Password, copy.Visibility);
        Assert.True(copy.IsPreview);
        Assert.Equal("0123456789abcdef", copy.AccessVersion);
        Assert.Equal(T0, copy.ConfigAsOf);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(99)]
    public void A_message_without_a_known_visibility_projects_a_private_store(int? visibility)
    {
        var copy = new StorefrontTaxCopy { StorefrontId = Guid.CreateVersion7(), Currency = "EUR" };
        StorefrontConfigConsumer.Apply(copy, Message(visibility, null));
        Assert.Equal(StorefrontVisibility.Private, copy.Visibility);
        Assert.Equal(CheckoutBlock.UnknownStorefront, CheckoutGate.AccessRefusal(copy, previewProof: false, passwordProof: false));
    }

    [Fact]
    public void An_older_snapshot_is_stale_a_newer_or_equal_one_is_not()
    {
        var copy = new StorefrontTaxCopy { StorefrontId = Guid.CreateVersion7(), Currency = "EUR", ConfigAsOf = T0 };
        Assert.True(StorefrontConfigConsumer.IsStale(copy, Message(4, T0.AddSeconds(-1))));
        Assert.False(StorefrontConfigConsumer.IsStale(copy, Message(4, T0)));
        Assert.False(StorefrontConfigConsumer.IsStale(copy, Message(4, T0.AddSeconds(1))));
    }

    [Fact]
    public void An_undated_snapshot_applies_only_to_a_copy_that_holds_no_as_of()
    {
        // ADR-0100: a publisher older than AsOf (rolling deploy) counts as the oldest once a dated snapshot has applied —
        // it must not re-open a store an operator just made private.
        var dated = new StorefrontTaxCopy { StorefrontId = Guid.CreateVersion7(), Currency = "EUR", ConfigAsOf = T0 };
        Assert.True(StorefrontConfigConsumer.IsStale(dated, Message(4, null)));
        var undated = new StorefrontTaxCopy { StorefrontId = Guid.CreateVersion7(), Currency = "EUR" };
        Assert.False(StorefrontConfigConsumer.IsStale(undated, Message(4, null)));
    }

    [Fact]
    public void An_undated_message_keeps_the_held_as_of()
    {
        // Apply is only reached when IsStale is false; even then an undated message never clears a held AsOf.
        var copy = new StorefrontTaxCopy { StorefrontId = Guid.CreateVersion7(), Currency = "EUR", ConfigAsOf = T0 };
        StorefrontConfigConsumer.Apply(copy, Message(4, null));
        Assert.Equal(T0, copy.ConfigAsOf);
    }
}
