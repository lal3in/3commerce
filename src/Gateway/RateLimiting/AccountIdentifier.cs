using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ThreeCommerce.Gateway.RateLimiting;

/// <summary>
/// The per-account rate-limit key for an identity mutation (ADR-0081): the normalised email from the JSON body
/// (login, register, convert-guest, password-reset request) or the session cookie (MFA challenge / step-up), hashed —
/// never the address itself, so no email lands in Redis keys or in the reject log. Reading the body is bounded and
/// rewinds it, so YARP still forwards the original bytes to Identity.
/// </summary>
public static class AccountIdentifier
{
    /// <summary>Larger bodies (or unreadable / non-JSON ones) get no account key; Identity rejects them anyway.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    private const string SessionCookie = "3c_session";

    public static async Task<string?> ResolveAsync(HttpContext context, AuthRoute route)
    {
        switch (RateLimitPolicy.AccountSourceFor(route))
        {
            case AccountSource.Email:
                var email = await ReadEmailAsync(context.Request, context.RequestAborted);
                return email is null ? null : "e:" + Hash(NormalizeEmail(email));
            case AccountSource.Session:
                return context.Request.Cookies.TryGetValue(SessionCookie, out var token) && !string.IsNullOrWhiteSpace(token)
                    ? "s:" + Hash(token)
                    : null;
            default:
                return null;
        }
    }

    /// <summary>Trimmed + lower-cased — the same address in any casing is one account.</summary>
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    /// <summary>
    /// The body's <c>email</c> property, matched case-insensitively and LAST one winning — how Identity's minimal-API
    /// binder reads it, so duplicate or re-cased keys can't make the gateway count a different account than Identity
    /// signs in.
    /// </summary>
    public static string? ExtractEmail(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? email = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("email", StringComparison.OrdinalIgnoreCase))
                {
                    email = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                }
            }

            return string.IsNullOrWhiteSpace(email) ? null : email;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadEmailAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        // Buffered so the bytes can be read here AND forwarded by the proxy; chunked bodies (no Content-Length — what
        // HttpClient's JsonContent sends from the Admin / Supplier Portal) are read up to the cap too.
        request.EnableBuffering(bufferThreshold: MaxBodyBytes + 1);
        var buffer = new byte[MaxBodyBytes + 1];
        var read = 0;
        try
        {
            int n;
            while (read < buffer.Length && (n = await request.Body.ReadAsync(buffer.AsMemory(read), ct)) > 0)
            {
                read += n;
            }
        }
        finally
        {
            request.Body.Position = 0;
        }

        return read > MaxBodyBytes ? null : ExtractEmail(buffer.AsSpan(0, read));
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 16).ToLowerInvariant();
}
