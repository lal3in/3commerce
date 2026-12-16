using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Tenancy;
using ThreeCommerce.Identity.Api.Endpoints;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure;
using ThreeCommerce.Identity.Infrastructure.Security;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Step-up MFA, the Identity half (ADR-0085, audit B6 / security F-E): introspection reports the MFA posture and the
/// last strong verification the gateway mints as <c>mfa</c> + <c>auth_time</c>; a step-up refreshes it; wrong step-up
/// codes count toward the login lockout; a TOTP code works once (challenge and step-up alike, also under concurrency);
/// secrets are AES-GCM sealed in the database and the startup pass seals legacy plaintext rows. Identity's own sensitive
/// endpoints (RBAC changes, operator password reset) refuse a caller without a fresh step-up and accept it after one —
/// with claims minted from the REAL introspection, as the gateway would.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase2Collection.Name)]
public class MfaStepUpTests(Phase2Fixture fixture)
{
    private const string Password = "a-strong-password";

    private sealed record EnrollStart(string SecretBase32, string OtpauthUri);

    private sealed record Introspected(Guid SessionId, Guid UserId, Guid TenantId, string Role, DateTimeOffset? StrongAuthAt, string? MfaPosture);

    [Fact]
    public async Task Introspection_reports_the_posture_and_a_step_up_refreshes_auth_time()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var (token, _) = await RegisterAndLoginAsync(client);

        var before = await IntrospectAsync(client, token);
        Assert.Equal("none", before.MfaPosture); // no factor; the test tenant's policy doesn't require one
        Assert.Null(before.StrongAuthAt);

        var secret = await EnrollAsync(client, token);
        var enrolled = await IntrospectAsync(client, token);
        Assert.Equal("enrolled", enrolled.MfaPosture);
        Assert.NotNull(enrolled.StrongAuthAt); // confirming proved possession

        await Task.Delay(1100); // auth_time has second resolution
        Assert.Equal(HttpStatusCode.OK, (await StepUpAsync(client, token, Code(secret, 0))).StatusCode);
        var stepped = await IntrospectAsync(client, token);
        Assert.True(stepped.StrongAuthAt > enrolled.StrongAuthAt);
    }

    [Fact]
    public async Task Wrong_step_up_codes_lock_the_account_like_wrong_challenge_codes()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var (token, email) = await RegisterAndLoginAsync(client);
        var secret = await EnrollAsync(client, token);
        var wrong = WrongCode(secret);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await StepUpAsync(client, token, wrong)).StatusCode);
        }

        var user = await UserAsync(identity, email);
        Assert.True(user.FailedLoginCount >= 5);
        Assert.NotNull(user.LockoutUntil);

        // Locked: even the right code is refused now, and so is the password.
        Assert.Equal(HttpStatusCode.Unauthorized, (await StepUpAsync(client, token, Code(secret, 0))).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("/login", new { email, password = Password })).StatusCode);
    }

    [Fact]
    public async Task A_totp_code_works_once_for_step_up_and_for_the_login_challenge()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var (token, email) = await RegisterAndLoginAsync(client);
        var secret = await EnrollAsync(client, token);

        var code = Code(secret, 0);
        Assert.Equal(HttpStatusCode.OK, (await StepUpAsync(client, token, code)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StepUpAsync(client, token, code)).StatusCode); // replayed

        // A pending login can't reuse it either; the next step's code completes it.
        var pending = SessionCookie(await client.PostAsJsonAsync("/login", new { email, password = Password }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "/mfa/challenge", new { code }, pending)).StatusCode);
        var nextStepAt = DateTimeOffset.UtcNow.AddSeconds(Totp.StepSeconds);
        Assert.Equal(HttpStatusCode.OK,
            (await PostAsync(client, "/mfa/challenge", new { code = Totp.Compute(secret, nextStepAt) }, pending)).StatusCode);

        // ...and a code of an earlier step than the last accepted one is refused too.
        Assert.Equal(HttpStatusCode.Unauthorized, (await StepUpAsync(client, token, Code(secret, 0))).StatusCode);
        var enrollment = await EnrollmentAsync(identity, email);
        Assert.Equal(Totp.StepOf(nextStepAt), enrollment.LastUsedTimeStep);
    }

    [Fact]
    public async Task Two_concurrent_step_ups_with_one_code_let_exactly_one_through()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var (token, _) = await RegisterAndLoginAsync(client);
        var secret = await EnrollAsync(client, token);

        var code = Code(secret, 0);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => StepUpAsync(client, token, code)));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
    }

    [Fact]
    public async Task The_secret_is_sealed_in_the_database_and_legacy_plaintext_rows_are_sealed_by_the_migration_pass()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var (token, email) = await RegisterAndLoginAsync(client);
        var secret = await EnrollAsync(client, token);

        var stored = await EnrollmentAsync(identity, email);
        Assert.StartsWith(TotpSecretProtector.Prefix, stored.ProtectedSecret);
        Assert.DoesNotContain(secret, stored.ProtectedSecret);

        // Turn the row back into what the migration finds: the plaintext Base32 secret (pre-ADR-0085).
        using (var scope = identity.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await db.RunInTenantScopeAsync(TenantContext.Platform(), () =>
                db.MfaEnrollments.Where(e => e.Id == stored.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.ProtectedSecret, secret)));
        }

        Assert.Equal(secret, (await EnrollmentAsync(identity, email)).ProtectedSecret);

        int sealedCount;
        using (var scope = identity.Services.CreateScope())
        {
            sealedCount = await MfaSecretSealer.SealAsync(
                scope.ServiceProvider.GetRequiredService<IdentityDbContext>(),
                identity.Services.GetRequiredService<TotpSecretProtector>(), NullLogger.Instance, default);
        }

        Assert.True(sealedCount >= 1);
        var resealed = await EnrollmentAsync(identity, email);
        Assert.StartsWith(TotpSecretProtector.Prefix, resealed.ProtectedSecret);
        Assert.DoesNotContain(secret, resealed.ProtectedSecret);

        // The sealed row still verifies; a second pass has nothing left to do for it.
        Assert.Equal(HttpStatusCode.OK, (await StepUpAsync(client, token, Code(secret, 0))).StatusCode);
        Assert.Equal(resealed.ProtectedSecret, (await EnrollmentAsync(identity, email)).ProtectedSecret);
    }

    [Fact]
    public async Task Rbac_changes_and_password_resets_need_a_fresh_step_up_and_succeed_after_one()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var (token, email) = await RegisterAndLoginAsync(client);
        var target = (await IntrospectAsync(client, token)).UserId;
        // The RBAC endpoints ask the PDP for rbac.role.manage (audit D3): the operator is platform staff.
        await MakePlatformAdminAsync(identity, target);

        // A second session opened BEFORE the factor exists: once enrolled, it holds no strong verification at all.
        var operatorSession = SessionCookie(await client.PostAsJsonAsync("/login", new { email, password = Password }));
        var secret = await EnrollAsync(client, token);
        var stale = await IntrospectAsync(client, operatorSession);
        Assert.Equal("enrolled", stale.MfaPosture);
        Assert.Null(stale.StrongAuthAt);

        var roleKey = $"stepup-{Guid.NewGuid():N}"[..20];
        var refused = await CreateRoleAsync(client, stale, roleKey);
        await AssertStepUpRequiredAsync(refused);
        await AssertStepUpRequiredAsync(await ResetPasswordAsync(client, stale, target));

        // Step up on that session, re-introspect (what the gateway does after the step-up), retry: allowed.
        Assert.Equal(HttpStatusCode.OK, (await StepUpAsync(client, operatorSession, Code(secret, 0))).StatusCode);
        var fresh = await IntrospectAsync(client, operatorSession);
        Assert.Equal(HttpStatusCode.Created, (await CreateRoleAsync(client, fresh, roleKey)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ResetPasswordAsync(client, fresh, target)).StatusCode);
    }

    [Fact]
    public async Task A_caller_without_a_factor_whose_policy_requires_one_is_told_to_enrol_and_one_whose_policy_does_not_passes()
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });

        var mustEnrol = await SendAsync(client, HttpMethod.Post, "/admin/rbac/roles",
            fixture.MintInternalClaims(Guid.CreateVersion7(), "admin", stepUp: StepUpClaims.EnrollmentRequired), NewRole());
        Assert.Equal(HttpStatusCode.Forbidden, mustEnrol.StatusCode);
        Assert.Equal("mfa_enrollment_required", await ErrorCodeAsync(mustEnrol));

        // Past the step-up gate the PDP decides (audit D3): a real staff member with the admin role.
        var admin = await PdpTestSupport.SeedStaffUserAsync(identity, "admin");
        var exempt = await SendAsync(client, HttpMethod.Post, "/admin/rbac/roles",
            fixture.MintInternalClaims(admin, "admin", stepUp: StepUpClaims.NotEnrolled), NewRole());
        Assert.Equal(HttpStatusCode.Created, exempt.StatusCode);

        // A token without any posture (an older gateway) fails closed.
        await AssertStepUpRequiredAsync(await SendAsync(client, HttpMethod.Post, "/admin/rbac/roles",
            fixture.MintInternalClaims(Guid.CreateVersion7(), "admin", stepUp: StepUpClaims.Missing), NewRole()));
    }

    [Theory]
    [InlineData("POST", "/admin/rbac/roles")]
    [InlineData("PUT", "/admin/rbac/roles/{id}/permissions")]
    [InlineData("DELETE", "/admin/rbac/roles/{id}")]
    [InlineData("POST", "/admin/rbac/memberships/{id}/roles/{id}")]
    [InlineData("DELETE", "/admin/rbac/memberships/{id}/roles/{id}")]
    [InlineData("POST", "/admin/users/{id}/reset-password?tenantId=00000000-0000-0000-0000-000000000001")]
    public async Task Every_sensitive_identity_endpoint_refuses_a_stale_step_up(string method, string path)
    {
        using var identity = fixture.CreateIdentityFactory();
        using var client = identity.CreateClient(new() { HandleCookies = false });
        var url = path.Replace("{id}", Guid.CreateVersion7().ToString());
        object? body = method == "DELETE" ? null : path.EndsWith("permissions") ? new { permissionKeys = Array.Empty<string>() } : path.EndsWith("/roles") ? NewRole() : new { };

        await AssertStepUpRequiredAsync(await SendAsync(client, new HttpMethod(method), url,
            fixture.MintInternalClaims(Guid.CreateVersion7(), "admin", stepUp: StepUpClaims.Stale), body));

        // Fresh: past the gate (the handler answers — created / not found / no content — never the step-up 403). The caller
        // is a real admin-role staff member, so the RBAC endpoints' PDP check (audit D3) allows it too.
        var admin = await PdpTestSupport.SeedStaffUserAsync(identity, "admin");
        var fresh = await SendAsync(client, new HttpMethod(method), url, fixture.MintInternalClaims(admin, "admin"), body);
        Assert.NotEqual(HttpStatusCode.Forbidden, fresh.StatusCode);
    }

    private static object NewRole() => new
    {
        tenantId = PdpTestSupport.DefaultTenant,
        key = $"su-{Guid.NewGuid():N}"[..20],
        name = "Step-up test role",
        description = "ADR-0085",
        permissionKeys = Array.Empty<string>(),
    };

    private Task<HttpResponseMessage> CreateRoleAsync(HttpClient client, Introspected caller, string key) =>
        SendAsync(client, HttpMethod.Post, "/admin/rbac/roles", ClaimsFrom(caller), new
        {
            tenantId = caller.TenantId,
            key,
            name = "Step-up test role",
            description = "ADR-0085",
            permissionKeys = Array.Empty<string>(),
        });

    private Task<HttpResponseMessage> ResetPasswordAsync(HttpClient client, Introspected caller, Guid target) =>
        SendAsync(client, HttpMethod.Post, $"/admin/users/{target}/reset-password?tenantId={caller.TenantId}", ClaimsFrom(caller), new { });

    // What the gateway mints from this introspection (admin role for the test — the posture and auth_time are real).
    private string ClaimsFrom(Introspected session) =>
        fixture.MintInternalClaims(session.UserId, "admin", tenantId: session.TenantId.ToString(),
            stepUp: new StepUpClaims(session.MfaPosture, session.StrongAuthAt));

    private static async Task AssertStepUpRequiredAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("step_up_required", await ErrorCodeAsync(response));
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string claims, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(InternalClaimsAuth.HeaderName, claims);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }

    private static async Task<(string Token, string Email)> RegisterAndLoginAsync(HttpClient client)
    {
        var email = $"stepup-{Guid.NewGuid():N}@example.com";
        await client.PostAsJsonAsync("/register", new { email, password = Password });
        return (SessionCookie(await client.PostAsJsonAsync("/login", new { email, password = Password })), email);
    }

    /// <summary>Enrols a factor, confirming with the PREVIOUS step's code so the current step stays unused.</summary>
    private static async Task<string> EnrollAsync(HttpClient client, string token)
    {
        var start = (await (await PostAsync(client, "/mfa/enroll/begin", null, token)).Content.ReadFromJsonAsync<EnrollStart>())!;
        var confirm = await PostAsync(client, "/mfa/enroll/confirm", new { code = Code(start.SecretBase32, -1) }, token);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        return start.SecretBase32;
    }

    private static string Code(string secret, int stepOffset) =>
        Totp.Compute(secret, DateTimeOffset.UtcNow.AddSeconds(stepOffset * Totp.StepSeconds));

    private static string WrongCode(string secret)
    {
        var valid = Enumerable.Range(-2, 5).Select(o => Code(secret, o)).ToHashSet();
        return Enumerable.Range(0, 20).Select(i => (123456 + (i * 7919)).ToString("D6")).First(c => !valid.Contains(c));
    }

    private static Task<HttpResponseMessage> StepUpAsync(HttpClient client, string token, string code) =>
        PostAsync(client, "/mfa/step-up", new { code }, token);

    // Platform staff is an explicit principal flag (audit D3, ADR-0093) — a registered user's principal never has it.
    private static async Task MakePlatformAdminAsync(WebApplicationFactory<ThreeCommerce.Identity.Api.IApiMarker> identity, Guid userId)
    {
        using var scope = identity.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await db.RunInTenantScopeAsync(TenantContext.Platform(), async () =>
        {
            var principalId = await db.Users.Where(u => u.Id == userId).Select(u => u.PrincipalId).SingleAsync();
            await db.Principals.Where(p => p.Id == principalId).ExecuteUpdateAsync(set => set.SetProperty(p => p.IsPlatformAdmin, true));
        });
    }

    private static async Task<Introspected> IntrospectAsync(HttpClient client, string token)
    {
        var response = await client.PostAsJsonAsync("/internal/introspection", new { token });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Introspected>())!;
    }

    private static async Task<User> UserAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<ThreeCommerce.Identity.Api.IApiMarker> identity, string email)
    {
        using var scope = identity.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        return await db.RunInTenantScopeAsync(TenantContext.Platform(), () => db.Users.AsNoTracking().SingleAsync(u => u.Email == email));
    }

    private static async Task<MfaEnrollment> EnrollmentAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<ThreeCommerce.Identity.Api.IApiMarker> identity, string email)
    {
        using var scope = identity.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        return await db.RunInTenantScopeAsync(TenantContext.Platform(), () =>
            db.MfaEnrollments.AsNoTracking()
                .Join(db.Users.Where(u => u.Email == email), e => e.UserId, u => u.Id, (e, _) => e)
                .SingleAsync());
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object? body, string sessionToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = body is null ? JsonContent.Create(new { }) : JsonContent.Create(body),
        };
        request.Headers.Add("Cookie", $"{AuthEndpoints.SessionCookieName}={sessionToken}");
        return await client.SendAsync(request);
    }

    private static string SessionCookie(HttpResponseMessage response)
    {
        var setCookie = string.Join(";", response.Headers.GetValues("Set-Cookie"));
        var start = setCookie.IndexOf("3c_session=", StringComparison.Ordinal) + "3c_session=".Length;
        return setCookie[start..setCookie.IndexOf(';', start)];
    }
}
