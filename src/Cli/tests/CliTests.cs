using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.Cli.Tests;

/// <summary>
/// The operator CLI (ADR-0026, def_3) had no tests (audit E15). The CLI is the real built tool run as a process against a
/// fake gateway on a loopback port, with its own HOME so the session file (~/.3commerce/config.json) is the test's:
/// <c>auth login</c> stores the gateway's opaque session token owner-only (with the MFA challenge when the account needs
/// one), <c>whoami</c> and every command present it as the <c>3c_session</c> cookie, <c>logout</c> revokes it at the
/// gateway and deletes the file; missing input fails with exit 2 before any request.
/// </summary>
public sealed class CliTests : IAsyncLifetime
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"3c-cli-{Guid.NewGuid():N}");
    private readonly ConcurrentQueue<Seen> _seen = new();
    private WebApplication _gateway = null!;
    private string _url = "";

    /// <summary>What the fake gateway answers to a login: whether the account has MFA, and whether the password is right.</summary>
    private bool _mfaRequired;
    private bool _loginRefused;

    private sealed record Seen(string Method, string Path, string? Cookie, string Body);

    private string ConfigPath => Path.Combine(_home, ".3commerce", "config.json");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_home);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _gateway = builder.Build();
        _gateway.Use(async (context, next) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            _seen.Enqueue(new(context.Request.Method, context.Request.Path + context.Request.QueryString,
                context.Request.Headers.Cookie.ToString() is { Length: > 0 } c ? c : null, body));
            await next();
        });
        _gateway.MapPost("/api/identity/login", (HttpContext http) =>
        {
            if (_loginRefused)
            {
                return Results.Problem(statusCode: 401, title: "Invalid credentials");
            }

            http.Response.Headers.Append("Set-Cookie", "3c_session=tok-abc123; path=/; httponly; samesite=lax");
            return Results.Json(new { mfaRequired = _mfaRequired });
        });
        _gateway.MapPost("/api/identity/mfa/challenge", () => Results.Json(new { ok = true }));
        _gateway.MapPost("/api/identity/logout", () => Results.NoContent());
        _gateway.MapGet("/api/identity/me", () => Results.Json(new { email = "ops@example.com", role = "admin" }));
        _gateway.MapGet("/api/identity/admin/rbac/roles", () => Results.Json(new[] { new { key = "admin" } }));
        await _gateway.StartAsync();
        _url = _gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        await _gateway.DisposeAsync();
        Directory.Delete(_home, recursive: true);
    }

    [Fact]
    public async Task Login_stores_the_session_token_owner_only_and_whoami_presents_it()
    {
        var login = await RunAsync("auth", "login", "--email", "ops@example.com", "--password", "pw-1", "--gateway", _url);

        Assert.Equal(0, login.Exit);
        Assert.Contains("status: logged-in", login.Out, StringComparison.Ordinal);
        var request = Assert.Single(_seen, s => s.Path == "/api/identity/login");
        using (var sent = JsonDocument.Parse(request.Body))
        {
            Assert.Equal("ops@example.com", sent.RootElement.GetProperty("email").GetString());
            Assert.Equal("pw-1", sent.RootElement.GetProperty("password").GetString());
        }

        using (var saved = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath)))
        {
            Assert.Equal("tok-abc123", saved.RootElement.GetProperty("sessionToken").GetString());
            Assert.Equal(_url, saved.RootElement.GetProperty("gateway").GetString());
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(ConfigPath));
        }

        // whoami needs no --gateway: the saved session remembers it.
        var whoami = await RunAsync("auth", "whoami");
        Assert.Equal(0, whoami.Exit);
        Assert.Contains("ops@example.com", whoami.Out, StringComparison.Ordinal);
        Assert.Equal("3c_session=tok-abc123", Assert.Single(_seen, s => s.Path == "/api/identity/me").Cookie);
    }

    [Fact]
    public async Task An_mfa_account_needs_the_code_and_the_challenge_carries_the_pending_session()
    {
        _mfaRequired = true;

        var withoutCode = await RunAsync("auth", "login", "--email", "ops@example.com", "--password", "pw-1", "--gateway", _url);
        Assert.Equal(2, withoutCode.Exit);
        Assert.Contains("--code", withoutCode.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(ConfigPath));

        var withCode = await RunAsync("auth", "login", "--email", "ops@example.com", "--password", "pw-1", "--code", "123456", "--gateway", _url);
        Assert.Equal(0, withCode.Exit);
        var challenge = Assert.Single(_seen, s => s.Path == "/api/identity/mfa/challenge");
        Assert.Equal("3c_session=tok-abc123", challenge.Cookie);
        Assert.Contains("\"code\":\"123456\"", challenge.Body, StringComparison.Ordinal);
        Assert.True(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task A_refused_login_exits_1_and_saves_nothing()
    {
        _loginRefused = true;

        var login = await RunAsync("auth", "login", "--email", "ops@example.com", "--password", "wrong", "--gateway", _url);

        Assert.Equal(1, login.Exit);
        Assert.Contains("Login failed (401)", login.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task Logout_revokes_the_session_at_the_gateway_and_deletes_the_file()
    {
        Assert.Equal(0, (await RunAsync("auth", "login", "--email", "ops@example.com", "--password", "pw-1", "--gateway", _url)).Exit);

        var logout = await RunAsync("auth", "logout");

        Assert.Equal(0, logout.Exit);
        Assert.Equal("3c_session=tok-abc123", Assert.Single(_seen, s => s.Path == "/api/identity/logout").Cookie);
        Assert.False(File.Exists(ConfigPath));

        // Logged out: an authenticated command now refuses locally, without calling the gateway.
        var whoami = await RunAsync("auth", "whoami");
        Assert.Equal(2, whoami.Exit);
        Assert.Contains("Not logged in", whoami.Err, StringComparison.Ordinal);
        Assert.DoesNotContain(_seen, s => s.Path == "/api/identity/me");
    }

    [Fact]
    public async Task Commands_refuse_missing_input_before_any_request()
    {
        Assert.Equal(0, (await RunAsync("auth", "login", "--email", "ops@example.com", "--password", "pw-1", "--gateway", _url)).Exit);
        var requestsAfterLogin = _seen.Count;

        Assert.Equal(2, (await RunAsync("auth", "login", "--email", "ops@example.com", "--gateway", _url)).Exit); // no --password
        var noTenant = await RunAsync("rbac", "roles");
        Assert.Equal(2, noTenant.Exit);
        Assert.Contains("--tenant", noTenant.Err, StringComparison.Ordinal);
        Assert.Equal(2, (await RunAsync("payout", "approve-bank", "--tenant", "t1", "--id", "x")).Exit); // high-risk: no --reason
        Assert.Equal(2, (await RunAsync("entity", "create", "--tenant", "t1")).Exit); // mutation without --body
        Assert.Equal(2, (await RunAsync("no-such-command")).Exit);
        Assert.Equal(requestsAfterLogin, _seen.Count);

        // With the tenant, the same command reaches the gateway with the session and the tenant query.
        var roles = await RunAsync("rbac", "roles", "--tenant", "t-1");
        Assert.Equal(0, roles.Exit);
        var call = Assert.Single(_seen, s => s.Path.StartsWith("/api/identity/admin/rbac/roles", StringComparison.Ordinal));
        Assert.Equal(("/api/identity/admin/rbac/roles?tenantId=t-1", "3c_session=tok-abc123"), (call.Path, call.Cookie));
    }

    [Fact]
    public void Options_parse_each_flag_and_ignore_unknown_or_valueless_ones()
    {
        var o = CliOptions.Parse([
            "--tenant", "t1", "--storefront", "s1", "--gateway", "http://gw", "--reason", "why", "--email", "e@x", "--password", "p",
            "--code", "123456", "--id", "i1", "--principal", "p1", "--body", "{}", "--output", "json", "--unknown", "u",
        ]);

        Assert.Equal(
            new CliOptions("json", "t1", "s1", "http://gw", "why", "e@x", "p", "123456", "i1", "p1", "{}"),
            o);

        var defaults = CliOptions.Parse(["--tenant"]); // a trailing flag without a value is ignored
        Assert.Equal(new CliOptions("table", null, null, null, null, null, null, null, null, null, null), defaults);
    }

    private sealed record Result(int Exit, string Out, string Err);

    private async Task<Result> RunAsync(params string[] args)
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "3commerce.Cli.dll");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(cli);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["HOME"] = _home;
        start.Environment["USERPROFILE"] = _home;
        start.Environment.Remove("THREECOMMERCE_GATEWAY_URL");

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return new Result(process.ExitCode, await stdout, await stderr);
    }
}
