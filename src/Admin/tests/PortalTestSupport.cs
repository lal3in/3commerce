using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ThreeCommerce.PortalTests;

/// <summary>
/// A stand-in for the gateway + Identity the Admin / Supplier Portal sign-in talks to (ADR-0084): issues session tokens,
/// answers <c>GET /session</c> 401 once a token is revoked, records every call. Passwords: <see cref="Password"/> signs
/// in; an account in <see cref="MustChange"/> gets <c>passwordChangeRequired</c> and its session holds no claims until
/// <c>PUT /password</c> with the right current password.
/// </summary>
public sealed class FakeGateway : HttpMessageHandler
{
    public const string Password = "correct-horse-battery";

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Cookie, string? Body)> Calls { get; } = new();
    public ConcurrentDictionary<string, bool> Revoked { get; } = new();
    public ConcurrentDictionary<string, bool> MustChange { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _tokenEmail = new();
    private int _issued;

    public bool AdminProbeSucceeds { get; set; } = true;

    public IEnumerable<string> Paths(HttpMethod method) => Calls.Where(c => c.Method == method).Select(c => c.Path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var cookie = request.Headers.TryGetValues("Cookie", out var c) ? string.Join(";", c) : null;
        var token = cookie is null ? null : Regex.Match(cookie, "3c_session=([^;]+)").Groups[1].Value;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Enqueue((request.Method, path, cookie, body));

        bool Live() => !string.IsNullOrEmpty(token) && _tokenEmail.ContainsKey(token) && !Revoked.ContainsKey(token)
                       && !MustChange.ContainsKey(_tokenEmail[token]);

        switch (request.Method.Method, path)
        {
            case ("POST", "/api/identity/login"):
                var login = System.Text.Json.JsonDocument.Parse(body!).RootElement;
                var email = login.GetProperty("email").GetString()!;
                if (login.GetProperty("password").GetString() != Password)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                var issued = $"tok-{Interlocked.Increment(ref _issued)}";
                _tokenEmail[issued] = email;
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { message = "ok", mfaRequired = false, passwordChangeRequired = MustChange.ContainsKey(email) }),
                };
                ok.Headers.Add("Set-Cookie", $"3c_session={issued}; path=/; httponly");
                return ok;
            case ("PUT", "/api/identity/password"):
                if (string.IsNullOrEmpty(token) || !_tokenEmail.TryGetValue(token, out var owner) || Revoked.ContainsKey(token))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                var change = System.Text.Json.JsonDocument.Parse(body!).RootElement;
                if (change.GetProperty("currentPassword").GetString() != Password)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }

                MustChange.TryRemove(owner, out _);
                return new HttpResponseMessage(HttpStatusCode.OK);
            case ("POST", "/api/identity/logout"):
                if (!string.IsNullOrEmpty(token))
                {
                    Revoked[token] = true;
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ("GET", "/api/identity/session"):
                return Live()
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { userId = Guid.CreateVersion7(), tenantId = (Guid?)null }) }
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            case ("GET", "/api/payments/admin/xero/sync-runs"):
                return Live() && AdminProbeSucceeds
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) }
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            default:
                // Pages the portal renders after sign-in call other gateway routes: an empty list keeps them quiet.
                return Live()
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) }
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
    }
}

/// <summary>A portal host with the fake gateway, a settable client address (header <c>X-Test-Peer</c>) and extra settings.</summary>
public sealed class PortalFactory<TEntry>(FakeGateway gateway, string environment = "Development", params (string Key, string? Value)[] settings)
    : WebApplicationFactory<TEntry> where TEntry : class
{
    public const string PeerHeader = "X-Test-Peer";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        foreach (var (key, value) in settings)
        {
            builder.UseSetting(key, value);
        }

        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "");
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient("gateway").ConfigurePrimaryHttpMessageHandler(() => gateway);
            services.AddSingleton<IStartupFilter, PeerAddressStartupFilter>();
        });
    }

    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private sealed class PeerAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(PeerHeader, out var peer) && IPAddress.TryParse(peer, out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }
}

/// <summary>Reads the antiforgery token a rendered form carries and posts forms like a browser.</summary>
public static partial class PortalForms
{
    public static async Task<string> AntiforgeryTokenAsync(HttpClient browser, string page)
    {
        var html = await (await browser.GetAsync(page)).Content.ReadAsStringAsync();
        var match = TokenInput().Match(html);
        Assert.True(match.Success, $"no antiforgery token rendered on {page}");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    public static Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, string? token, params (string Key, string Value)[] fields)
    {
        var all = fields.ToList();
        if (token is not null)
        {
            all.Add(("__RequestVerificationToken", token));
        }

        return browser.PostAsync(path, new FormUrlEncodedContent(all.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))));
    }

    public static async Task<HttpResponseMessage> SignInAsync(HttpClient browser, string email)
    {
        var token = await AntiforgeryTokenAsync(browser, "/login");
        return await PostAsync(browser, "/auth/login", token, ("email", email), ("password", FakeGateway.Password));
    }

    public static string? Location(HttpResponseMessage response) => response.Headers.Location?.OriginalString;

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenInput();
}
