using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Components.Authorization;
using ThreeCommerce.Admin.Services;

namespace ThreeCommerce.Admin.Tests;

/// <summary>
/// The admin UI offers only what the operator's effective permissions allow (audit E13; the services still re-decide
/// every call): a custom-role admin without <c>payment.refund</c> is not offered Refund, one with it is; platform-only
/// surfaces need platform staff; an unreadable answer fails closed and is retried (not cached).
/// </summary>
public class AdminPermissionsTests
{
    [Fact]
    public async Task Without_payment_refund_the_operator_is_not_offered_refunds_and_with_it_they_are()
    {
        var without = Permissions(Ok("""{"isPlatformAdmin":false,"permissions":["order.view","subscription.manage"]}"""));
        var with = Permissions(Ok("""{"isPlatformAdmin":false,"permissions":["order.view","payment.refund"]}"""));

        Assert.False(await without.HasAsync(AdminPermissions.PaymentRefund));
        Assert.True(await without.HasAsync(AdminPermissions.SubscriptionManage));
        Assert.True(await with.HasAsync(AdminPermissions.PaymentRefund));
        Assert.False(await with.HasAsync(AdminPermissions.SubscriptionManage));
    }

    [Fact]
    public async Task Platform_only_surfaces_need_platform_staff_even_if_the_key_is_listed()
    {
        var tenantAdmin = Permissions(Ok($$"""{"isPlatformAdmin":false,"permissions":["{{AdminPermissions.WebhookSecretManage}}"]}"""));
        var staff = Permissions(Ok($$"""{"isPlatformAdmin":true,"permissions":["{{AdminPermissions.WebhookSecretManage}}"]}"""));

        Assert.False(await tenantAdmin.HasPlatformAsync(AdminPermissions.WebhookSecretManage));
        Assert.True(await staff.HasPlatformAsync(AdminPermissions.WebhookSecretManage));
    }

    [Fact]
    public async Task An_unreadable_answer_denies_and_is_asked_again_next_time()
    {
        var permissions = Permissions(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Ok("""{"isPlatformAdmin":false,"permissions":["rbac.role.manage"]}"""));

        Assert.False(await permissions.HasAsync(AdminPermissions.RbacManage));
        Assert.True(await permissions.HasAsync(AdminPermissions.RbacManage));
    }

    [Fact]
    public async Task A_malformed_answer_denies_instead_of_breaking_the_page()
    {
        var permissions = Permissions(Ok("[]"));

        Assert.False(await permissions.HasAsync(AdminPermissions.PaymentRefund));
    }

    [Fact]
    public async Task Permissions_are_read_once_per_circuit()
    {
        var handler = new Handler(Ok("""{"isPlatformAdmin":false,"permissions":["rbac.role.view"]}"""));
        var permissions = new AdminPermissions(new GatewayClient(new Factory(handler), new SignedIn(), new StepUpPrompt()));

        Assert.True(await permissions.HasAsync(AdminPermissions.RbacView));
        Assert.False(await permissions.HasAsync(AdminPermissions.RbacManage));
        Assert.Equal(1, handler.Calls);
    }

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static AdminPermissions Permissions(params HttpResponseMessage[] responses) =>
        new(new GatewayClient(new Factory(new Handler(responses)), new SignedIn(), new StepUpPrompt()));

    private sealed class Handler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://gateway") };
    }

    private sealed class SignedIn : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(GatewayClient.SessionClaim, "tok")], "test"))));
    }
}
