namespace ThreeCommerce.Admin.Services;

/// <summary>
/// The signed-in operator's effective permissions (Identity <c>GET /me/permissions</c>), loaded once per circuit.
/// Advisory UX only (ADR-0025): it hides or disables what the operator cannot do — every service still re-decides
/// through the PDP and answers 403 (refund_permission_enforcement). Fails closed: if the permissions can't be
/// read, nothing guarded is offered.
/// </summary>
public sealed class AdminPermissions(GatewayClient gateway)
{
    /// <summary>Issue refunds — Payments <c>POST /admin/refunds</c>, Support instant refund + RMA approval.</summary>
    public const string PaymentRefund = "payment.refund";

    /// <summary>Renew (charge now / bill early) and cancel subscriptions — Payments <c>POST /admin/subscriptions/{id}/renew|cancel</c> (ADR-0096).</summary>
    public const string SubscriptionManage = "subscription.manage";

    /// <summary>Register / deactivate webhook signing secrets — platform staff only (audit D2, ADR-0092).</summary>
    public const string WebhookSecretManage = "payment.webhook_secret.manage";

    /// <summary>See roles and permissions — Identity <c>/admin/rbac</c> reads (ADR-0025).</summary>
    public const string RbacView = "rbac.role.view";

    /// <summary>Create / edit / clone / delete roles — Identity <c>/admin/rbac</c> writes (ADR-0025).</summary>
    public const string RbacManage = "rbac.role.manage";

    private HashSet<string>? _granted;
    private bool _isPlatformAdmin;

    public async Task<bool> HasAsync(string permissionKey) =>
        await LoadAsync() && _granted!.Contains(permissionKey);

    /// <summary>
    /// Whether the operator is platform staff holding <paramref name="permissionKey"/> — what a platform-only surface
    /// (webhook secrets, ADR-0092) needs; the service re-decides it the same way.
    /// </summary>
    public async Task<bool> HasPlatformAsync(string permissionKey) =>
        await LoadAsync() && _isPlatformAdmin && _granted!.Contains(permissionKey);

    private async Task<bool> LoadAsync()
    {
        if (_granted is null)
        {
            MyPermissions? me;
            try
            {
                me = await gateway.GetAsync<MyPermissions>("/api/identity/me/permissions");
            }
            catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or NotSupportedException)
            {
                me = null;
            }

            if (me is null)
            {
                // Don't cache a failed read: deny now, and the next page load asks again.
                return false;
            }

            _granted = new HashSet<string>(me.Permissions, StringComparer.Ordinal);
            _isPlatformAdmin = me.IsPlatformAdmin;
        }

        return true;
    }

    private sealed record MyPermissions(bool IsPlatformAdmin, List<string> Permissions);
}
