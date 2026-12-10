namespace ThreeCommerce.Catalog.Domain;

/// <summary>What an anonymous (or token-carrying) caller may see of a storefront (audit B4, ADR-0083).</summary>
public enum StorefrontAccess
{
    /// <summary>The store is shown: its config, catalog and checkout.</summary>
    Open = 1,

    /// <summary>A Password store without a valid password token: only its id and name, for the password page.</summary>
    PasswordRequired = 2,

    /// <summary>Not shown at all — answered exactly like a store that does not exist (404).</summary>
    Hidden = 3,
}

/// <summary>
/// THE storefront visibility rule (ADR-0083, plan D5), kept pure so every Catalog surface decides alike:
/// <list type="bullet">
/// <item>only Active and Preview stores are ever shown; Draft / Paused / Archived are hidden;</item>
/// <item>an operator's preview token opens the store whatever its visibility, also in Preview;</item>
/// <item>a Preview store is otherwise hidden — previewing is for operators, through a preview link;</item>
/// <item>an Active store is open when Public, needs a password token when Password, and is hidden when Private or
/// InviteOnly (there is no invite model, so InviteOnly behaves as Private).</item>
/// </list>
/// The caller turns the request's verified tokens into the two proofs; a password proof counts only when the token's
/// version is the store's current password version (a hash of <see cref="Storefront.AccessPasswordHash"/>).
/// </summary>
public static class StorefrontAccessPolicy
{
    public static StorefrontAccess Decide(StorefrontState state, StorefrontVisibility visibility, bool previewProof, bool passwordProof)
    {
        if (state is not (StorefrontState.Active or StorefrontState.Preview))
        {
            return StorefrontAccess.Hidden;
        }

        if (previewProof)
        {
            return StorefrontAccess.Open;
        }

        if (state == StorefrontState.Preview)
        {
            return StorefrontAccess.Hidden;
        }

        return visibility switch
        {
            StorefrontVisibility.Public => StorefrontAccess.Open,
            StorefrontVisibility.Password => passwordProof ? StorefrontAccess.Open : StorefrontAccess.PasswordRequired,
            _ => StorefrontAccess.Hidden,
        };
    }

    /// <summary>Search engines may index the store: Active, Public and reached without any token.</summary>
    public static bool Indexable(StorefrontState state, StorefrontVisibility visibility) =>
        state == StorefrontState.Active && visibility == StorefrontVisibility.Public;
}
