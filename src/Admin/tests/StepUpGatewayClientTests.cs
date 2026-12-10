using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using ThreeCommerce.Admin.Services;

namespace ThreeCommerce.Admin.Tests;

/// <summary>
/// The Admin's half of step-up MFA (ADR-0085): a mutation answered <c>403 step_up_required</c> opens the page's step-up
/// dialog, the code goes to <c>/api/identity/mfa/step-up</c>, and the SAME request (body + Idempotency-Key) is sent again.
/// A wrong code re-opens the dialog with a message; cancelling returns the 403 to the page; a page without a dialog never
/// prompts; any other 403 (a missing permission) is not a step-up.
/// </summary>
public class StepUpGatewayClientTests
{
    [Fact]
    public async Task A_step_up_required_answer_asks_for_a_code_verifies_it_and_retries_the_same_request()
    {
        var gateway = new FakeGateway(StepUpRequired(), Ok(), Created());
        var (client, prompt) = Client(gateway);
        var dialog = new ScriptedDialog(prompt, "123456");

        var response = await client.PostAsync("/api/payments/admin/refunds", new { orderId = Guid.Empty, amountMinor = 100 }, idempotencyKey: "refund-1");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(["/api/payments/admin/refunds", "/api/identity/mfa/step-up", "/api/payments/admin/refunds"], gateway.Paths);
        Assert.Equal("{\"code\":\"123456\"}", gateway.Bodies[1]);
        Assert.Equal(gateway.Bodies[0], gateway.Bodies[2]);                   // same body …
        Assert.Equal(["refund-1", null, "refund-1"], gateway.IdempotencyKeys); // … same key
        Assert.All(gateway.Cookies, c => Assert.Equal("3c_session=tok", c));
        Assert.False(prompt.IsOpen);
        Assert.Equal(1, dialog.Prompts);
    }

    [Fact]
    public async Task A_wrong_code_reopens_the_dialog_with_a_message()
    {
        var gateway = new FakeGateway(StepUpRequired(), new HttpResponseMessage(HttpStatusCode.Unauthorized), Ok(), Created());
        var (client, prompt) = Client(gateway);
        var dialog = new ScriptedDialog(prompt, "111111", "222222");

        var response = await client.PutAsync("/api/identity/admin/rbac/roles/1/permissions", new { permissionKeys = Array.Empty<string>() });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([null, "StepUp.Wrong"], dialog.ErrorKeys);
    }

    [Fact]
    public async Task Cancelling_returns_the_403_to_the_page()
    {
        var gateway = new FakeGateway(StepUpRequired());
        var (client, prompt) = Client(gateway);
        _ = new ScriptedDialog(prompt /* no codes: cancels */);

        var response = await client.DeleteAsync("/api/identity/admin/rbac/roles/1");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("fresh two-factor", GatewayError.Humanize(await response.Content.ReadAsStringAsync()));
        Assert.Single(gateway.Paths);
    }

    [Fact]
    public async Task Without_a_dialog_on_the_page_nobody_is_asked()
    {
        var gateway = new FakeGateway(StepUpRequired());
        var (client, _) = Client(gateway);

        var response = await client.PostAsync("/api/identity/admin/users/1/reset-password");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Single(gateway.Paths);
    }

    [Fact]
    public async Task A_permission_403_is_not_a_step_up()
    {
        var denied = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = JsonContent.Create(new { title = "Permission required", errorCode = "permission_denied" }),
        };
        var gateway = new FakeGateway(denied);
        var (client, prompt) = Client(gateway);
        var dialog = new ScriptedDialog(prompt, "123456");

        var response = await client.PostAsync("/api/payments/admin/refunds", new { });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, dialog.Prompts);
    }

    private static HttpResponseMessage StepUpRequired() => new(HttpStatusCode.Forbidden)
    {
        Content = JsonContent.Create(new
        {
            title = "Verification required",
            detail = "This action needs a fresh two-factor verification (within the last 10 minutes). Verify your code, then try again.",
            errorCode = "step_up_required",
        }),
    };

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = "ok" }) };

    private static HttpResponseMessage Created() => new(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = 1 }) };

    private static (GatewayClient Client, StepUpPrompt Prompt) Client(FakeGateway gateway)
    {
        var prompt = new StepUpPrompt();
        return (new GatewayClient(new Factory(gateway), new SignedIn(), prompt), prompt);
    }

    /// <summary>Plays the page's dialog: answers each prompt with the next code, then cancels.</summary>
    private sealed class ScriptedDialog
    {
        private readonly Queue<string> _codes;

        public ScriptedDialog(StepUpPrompt prompt, params string[] codes)
        {
            _codes = new Queue<string>(codes);
            prompt.Attach();
            prompt.Changed += () =>
            {
                if (prompt.IsOpen && !prompt.IsVerifying)
                {
                    Prompts++;
                    ErrorKeys.Add(prompt.ErrorKey);
                    _ = _codes.TryDequeue(out var code) ? prompt.SubmitAsync(code) : prompt.CancelAsync();
                }

                return Task.CompletedTask;
            };
        }

        public int Prompts { get; private set; }

        public List<string?> ErrorKeys { get; } = [];
    }

    private sealed class FakeGateway(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<string> Paths { get; } = [];

        public List<string?> Bodies { get; } = [];

        public List<string?> IdempotencyKeys { get; } = [];

        public List<string> Cookies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(request.Content is null ? null : JsonSerializer.Serialize(JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement));
            IdempotencyKeys.Add(request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null);
            Cookies.Add(request.Headers.TryGetValues("Cookie", out var cookies) ? cookies.Single() : string.Empty);
            return _responses.Dequeue();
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
