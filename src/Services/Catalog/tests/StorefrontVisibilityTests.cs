using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess;
using ThreeCommerce.Catalog.Api.Endpoints;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure.Security;

namespace ThreeCommerce.Catalog.Tests;

/// <summary>
/// ADR-0083 (audit B4, security F-M, plan D5): who may see a storefront — the pure policy, the access token that proves a
/// password or a preview link, the Argon2id access password, and how the API combines them.
/// </summary>
public class StorefrontVisibilityTests
{
    private const string Key = "unit-test-storefront-access-key-0123456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    // ---- the policy ----

    [Theory]
    [InlineData(StorefrontState.Draft)]
    [InlineData(StorefrontState.Paused)]
    [InlineData(StorefrontState.Archived)]
    public void A_store_that_is_not_active_or_in_preview_is_hidden_even_with_every_token(StorefrontState state) =>
        Assert.Equal(StorefrontAccess.Hidden, StorefrontAccessPolicy.Decide(state, StorefrontVisibility.Public, true, true));

    [Fact]
    public void An_active_store_is_open_public_locked_password_and_hidden_private_or_invite_only()
    {
        Assert.Equal(StorefrontAccess.Open, StorefrontAccessPolicy.Decide(StorefrontState.Active, StorefrontVisibility.Public, false, false));
        Assert.Equal(StorefrontAccess.PasswordRequired, StorefrontAccessPolicy.Decide(StorefrontState.Active, StorefrontVisibility.Password, false, false));
        Assert.Equal(StorefrontAccess.Open, StorefrontAccessPolicy.Decide(StorefrontState.Active, StorefrontVisibility.Password, false, true));
        Assert.Equal(StorefrontAccess.Hidden, StorefrontAccessPolicy.Decide(StorefrontState.Active, StorefrontVisibility.Private, false, true));
        // No invite model exists, so InviteOnly behaves as Private (ADR-0083).
        Assert.Equal(StorefrontAccess.Hidden, StorefrontAccessPolicy.Decide(StorefrontState.Active, StorefrontVisibility.InviteOnly, false, true));
    }

    [Theory]
    [InlineData(StorefrontVisibility.Public)]
    [InlineData(StorefrontVisibility.Password)]
    [InlineData(StorefrontVisibility.Private)]
    public void A_preview_store_is_hidden_without_a_preview_token_and_open_with_one(StorefrontVisibility visibility)
    {
        Assert.Equal(StorefrontAccess.Hidden, StorefrontAccessPolicy.Decide(StorefrontState.Preview, visibility, false, true));
        Assert.Equal(StorefrontAccess.Open, StorefrontAccessPolicy.Decide(StorefrontState.Preview, visibility, true, false));
    }

    [Fact]
    public void A_preview_token_opens_an_active_private_store() =>
        Assert.Equal(StorefrontAccess.Open, StorefrontAccessPolicy.Decide(StorefrontState.Active, StorefrontVisibility.Private, true, false));

    [Fact]
    public void Only_an_active_public_store_is_indexable()
    {
        Assert.True(StorefrontAccessPolicy.Indexable(StorefrontState.Active, StorefrontVisibility.Public));
        Assert.False(StorefrontAccessPolicy.Indexable(StorefrontState.Active, StorefrontVisibility.Password));
        Assert.False(StorefrontAccessPolicy.Indexable(StorefrontState.Preview, StorefrontVisibility.Public));
    }

    // ---- the token ----

    [Fact]
    public void A_minted_token_verifies_to_its_grant()
    {
        var id = Guid.CreateVersion7();
        var token = StorefrontAccessToken.Mint(Key, id, StorefrontAccessKind.Password, Now.AddHours(1), "v1abc");
        var grant = StorefrontAccessToken.TryVerify(token, Key, Now);
        Assert.NotNull(grant);
        Assert.Equal(id, grant.StorefrontId);
        Assert.Equal(StorefrontAccessKind.Password, grant.Kind);
        Assert.Equal("v1abc", grant.Version);
        Assert.Equal(id, StorefrontAccessToken.PeekStorefrontId(token));
    }

    [Fact]
    public void A_token_is_refused_when_expired_forged_tampered_or_signed_with_another_key()
    {
        var id = Guid.CreateVersion7();
        var token = StorefrontAccessToken.Mint(Key, id, StorefrontAccessKind.Preview, Now.AddMinutes(5));
        Assert.Null(StorefrontAccessToken.TryVerify(token, Key, Now.AddMinutes(5)));          // expired
        Assert.Null(StorefrontAccessToken.TryVerify(token, Key + "x", Now));                  // other key
        Assert.Null(StorefrontAccessToken.TryVerify(token, null, Now));                       // no key = fail closed
        var other = Guid.CreateVersion7().ToString("N");
        Assert.Null(StorefrontAccessToken.TryVerify(token.Replace(id.ToString("N"), other), Key, Now)); // another store
        Assert.Null(StorefrontAccessToken.TryVerify(token.Replace(".v.", ".p."), Key, Now));            // another kind
        Assert.Null(StorefrontAccessToken.TryVerify("sfa1.not-a-token", Key, Now));
        Assert.Null(StorefrontAccessToken.TryVerify(string.Empty, Key, Now));
    }

    [Fact]
    public void Grants_are_read_from_the_comma_separated_header_and_bad_tokens_are_skipped()
    {
        Guid a = Guid.CreateVersion7(), b = Guid.CreateVersion7();
        var request = new DefaultHttpContext().Request;
        request.Headers[StorefrontAccessToken.Header] = string.Join(", ",
            StorefrontAccessToken.Mint(Key, a, StorefrontAccessKind.Password, Now.AddHours(1), "x"),
            "garbage",
            StorefrontAccessToken.Mint(Key, b, StorefrontAccessKind.Preview, Now.AddHours(1)));
        var grants = StorefrontAccessToken.ReadGrants(request, Key, Now);
        Assert.Equal([a, b], grants.Select(g => g.StorefrontId));
    }

    [Fact]
    public void The_password_version_changes_with_every_new_hash_and_is_empty_without_one()
    {
        var hasher = new StorefrontPasswordHasher();
        var first = StorefrontAccessToken.PasswordVersion(hasher.Hash("correct horse"));
        var again = StorefrontAccessToken.PasswordVersion(hasher.Hash("correct horse"));
        Assert.Equal(16, first.Length);
        Assert.NotEqual(first, again); // fresh salt → a re-set password revokes older tokens
        Assert.Equal(string.Empty, StorefrontAccessToken.PasswordVersion(null));
    }

    [Fact]
    public void The_dev_key_is_used_only_in_development()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal(StorefrontAccessToken.DevSigningKey, StorefrontAccessToken.ResolveKey(empty, Env("Development")));
        Assert.Null(StorefrontAccessToken.ResolveKey(empty, Env("Production")));
        var devKeyInProd = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["StorefrontAccess:SigningKey"] = StorefrontAccessToken.DevSigningKey,
        }).Build();
        Assert.Null(StorefrontAccessToken.ResolveKey(devKeyInProd, Env("Production")));
        var tooShort = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["StorefrontAccess:SigningKey"] = "short",
        }).Build();
        Assert.Null(StorefrontAccessToken.ResolveKey(tooShort, Env("Development")));
    }

    // ---- the access password ----

    [Fact]
    public void The_access_password_is_argon2id_and_verifies_only_itself()
    {
        var hasher = new StorefrontPasswordHasher();
        var hash = hasher.Hash("open sesame 42");
        Assert.StartsWith("argon2id$m=19456,t=2,p=1$", hash);
        Assert.True(hasher.Verify("open sesame 42", hash));
        Assert.False(hasher.Verify("open sesame 43", hash));
        Assert.False(hasher.Verify("open sesame 42", "argon2id$m=99999999,t=2,p=1$AAAA$AAAA")); // absurd params refused
        Assert.False(hasher.Verify("open sesame 42", "not a hash"));
        Assert.False(hasher.Verify("open sesame 42", null));
    }

    [Fact]
    public void Switching_to_password_needs_a_password_and_an_edit_without_one_keeps_it()
    {
        var store = Storefront.Create(Guid.CreateVersion7(), "Members", Now);
        var ex = Assert.Throws<CatalogRuleException>(() => store.SetVisibility(StorefrontVisibility.Password, null, Now));
        Assert.Equal("AccessPassword", ex.Field);

        store.SetVisibility(StorefrontVisibility.Password, "argon2id$hash-1", Now);
        store.SetVisibility(StorefrontVisibility.Password, null, Now);  // e.g. a currency edit
        Assert.Equal("argon2id$hash-1", store.AccessPasswordHash);

        store.SetVisibility(StorefrontVisibility.Public, null, Now);    // leaving Password drops it…
        Assert.Null(store.AccessPasswordHash);
        Assert.Throws<CatalogRuleException>(() => store.SetVisibility(StorefrontVisibility.Password, null, Now)); // …so back asks again
    }

    // ---- the gate (policy + tokens + current password version) ----

    [Fact]
    public void A_password_token_counts_only_for_the_stores_current_password()
    {
        var store = Storefront.Create(Guid.CreateVersion7(), "Members", Now);
        store.SetVisibility(StorefrontVisibility.Password, "argon2id$hash-1", Now);
        ForceState(store, StorefrontState.Active);
        var version = StorefrontAccessToken.PasswordVersion(store.AccessPasswordHash);
        var grant = new StorefrontAccessGrant(store.Id, StorefrontAccessKind.Password, version, Now.AddHours(1));

        Assert.Equal(StorefrontAccess.PasswordRequired, StorefrontAccessGate.Evaluate(store, []));
        Assert.Equal(StorefrontAccess.Open, StorefrontAccessGate.Evaluate(store, [grant]));
        Assert.Equal(StorefrontAccess.PasswordRequired,
            StorefrontAccessGate.Evaluate(store, [grant with { StorefrontId = Guid.CreateVersion7() }])); // another store's token

        store.SetVisibility(StorefrontVisibility.Password, "argon2id$hash-2", Now); // the operator changed the password
        Assert.Equal(StorefrontAccess.PasswordRequired, StorefrontAccessGate.Evaluate(store, [grant]));
    }

    private static void ForceState(Storefront store, StorefrontState state) =>
        typeof(Storefront).GetProperty(nameof(Storefront.State))!.SetValue(store, state);

    private static IHostEnvironment Env(string name) => new TestEnvironment { EnvironmentName = name };

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
