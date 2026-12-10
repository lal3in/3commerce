using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Identity.Api.Endpoints;
using ThreeCommerce.Identity.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit F-O (ADR-0084), through the real Identity host: an operator password reset ends every session of the user
/// (an old token introspects 401), clears the lockout, is audited, and the temporary password only opens a claim-less
/// session until <c>PUT /password</c> replaces it — which then ends every other session.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase2Collection.Name)]
public class AdminPasswordResetSessionTests(Phase2Fixture fixture)
{
    private sealed record Introspected(Guid SessionId, Guid UserId, Guid TenantId, string Role);

    private sealed record ResetResponse(string TemporaryPassword);

    private sealed record LoginBody(string Message, bool MfaRequired, bool PasswordChangeRequired);

    [Fact]
    public async Task Admin_reset_revokes_sessions_clears_lockout_and_forces_a_password_change()
    {
        var audits = new CapturingAuditRecorder();
        using var baseFactory = fixture.CreateIdentityFactory();
        using var identity = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IAuditRecorder>(_ => audits)));
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var email = $"reset-{Guid.NewGuid():N}@example.com";
        const string original = "the-original-password";
        await client.PostAsJsonAsync("/register", new { email, password = original });

        var oldToken = SessionCookie(await client.PostAsJsonAsync("/login", new { email, password = original }));
        var session = await (await client.PostAsJsonAsync("/internal/introspection", new { token = oldToken }))
            .Content.ReadFromJsonAsync<Introspected>();
        Assert.NotNull(session);

        // A couple of wrong passwords + a lockout the reset must clear.
        for (var i = 0; i < 6; i++)
        {
            await client.PostAsJsonAsync("/login", new { email, password = "wrong-password!" });
        }

        // The operator resets the password (admin claims for the user's tenant).
        using var reset = new HttpRequestMessage(HttpMethod.Post, $"/admin/users/{session.UserId}/reset-password?tenantId={session.TenantId}");
        var operatorId = Guid.CreateVersion7();
        reset.Headers.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(operatorId, "admin", tenantId: session.TenantId.ToString()));
        var resetResponse = await client.SendAsync(reset);
        Assert.Equal(HttpStatusCode.OK, resetResponse.StatusCode);
        var temporary = (await resetResponse.Content.ReadFromJsonAsync<ResetResponse>())!.TemporaryPassword;

        // 1. The pre-reset session is dead (the attacker's included).
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/internal/introspection", new { token = oldToken })).StatusCode);

        // 2. Lockout cleared + must-change set + the reset audited (who reset whose password, never the password).
        using (var scope = identity.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.RunInTenantScopeAsync(TenantContext.ForTenant(session.TenantId),
                () => db.Users.AsNoTracking().SingleAsync(u => u.Id == session.UserId));
            Assert.Null(user.LockoutUntil);
            Assert.Equal(0, user.FailedLoginCount);
            Assert.True(user.MustChangePassword);
        }

        var audit = Assert.Single(audits.Drafts, d => d.Action == "identity.user.reset_password");
        Assert.Equal(operatorId, audit.ActorId);
        Assert.Equal(session.UserId.ToString(), audit.ResourceId);
        Assert.DoesNotContain(temporary, audit.Summary ?? string.Empty, StringComparison.Ordinal);

        // 3. The temporary password signs in, but that session holds no claims until the password is changed.
        var login = await client.PostAsJsonAsync("/login", new { email, password = temporary });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True((await login.Content.ReadFromJsonAsync<LoginBody>())!.PasswordChangeRequired);
        var pendingToken = SessionCookie(login);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/internal/introspection", new { token = pendingToken })).StatusCode);

        // A second sign-in with the temporary password, to prove the change ends the OTHER sessions.
        var otherToken = SessionCookie(await client.PostAsJsonAsync("/login", new { email, password = temporary }));

        // 4. PUT /password: no session 401; wrong current password / unchanged one 400; right one 200.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/password",
            new { currentPassword = temporary, newPassword = "a-brand-new-password" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangePassword(client, pendingToken, "not-the-temp-pw", "a-brand-new-password")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangePassword(client, pendingToken, temporary, temporary)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangePassword(client, pendingToken, temporary, "short")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ChangePassword(client, pendingToken, temporary, "a-brand-new-password")).StatusCode);

        // 5. This session now carries claims; the other one was signed out; the new password works, the temp doesn't.
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/internal/introspection", new { token = pendingToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/internal/introspection", new { token = otherToken })).StatusCode);
        var fresh = await client.PostAsJsonAsync("/login", new { email, password = "a-brand-new-password" });
        Assert.False((await fresh.Content.ReadFromJsonAsync<LoginBody>())!.PasswordChangeRequired);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/login", new { email, password = temporary })).StatusCode);
    }

    private sealed class CapturingAuditRecorder : IAuditRecorder
    {
        public System.Collections.Concurrent.ConcurrentQueue<AuditDraft> Drafts { get; } = new();

        public Task RecordAsync(AuditDraft draft, CancellationToken ct)
        {
            Drafts.Enqueue(draft);
            return Task.CompletedTask;
        }
    }

    private static async Task<HttpResponseMessage> ChangePassword(HttpClient client, string token, string current, string next)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/password")
        {
            Content = JsonContent.Create(new { currentPassword = current, newPassword = next }),
        };
        request.Headers.Add("Cookie", $"{AuthEndpoints.SessionCookieName}={token}");
        return await client.SendAsync(request);
    }

    private static string SessionCookie(HttpResponseMessage response)
    {
        var setCookie = response.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith(AuthEndpoints.SessionCookieName, StringComparison.Ordinal));
        return setCookie.Split(';')[0].Split('=', 2)[1];
    }
}
