using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;

namespace ThreeCommerce.Admin.Services;

/// <summary>
/// Calls the YARP gateway like any other client (ADR-0019) — forwards the admin's session
/// cookie. The admin app holds NO service references and no database access.
/// A sensitive mutation answered <c>403 step_up_required</c> (ADR-0085) asks the page's step-up dialog for an
/// authenticator code, verifies it at <c>/api/identity/mfa/step-up</c> and sends the request again — the page only sees
/// the final answer (or the 403, when the operator cancels or the page has no dialog).
/// </summary>
public sealed class GatewayClient(IHttpClientFactory factory, AuthenticationStateProvider auth, StepUpPrompt stepUp)
{
    public const string SessionClaim = "3c_session";
    public const string StepUpRequiredCode = "step_up_required";
    private const int MaxStepUpAttempts = 3;

    private async Task<HttpClient> ClientAsync()
    {
        var client = factory.CreateClient("gateway");
        var state = await auth.GetAuthenticationStateAsync();
        var token = state.User.FindFirstValue(SessionClaim);
        if (!string.IsNullOrEmpty(token))
        {
            client.DefaultRequestHeaders.Add("Cookie", $"3c_session={token}");
        }

        return client;
    }

    /// <summary>Response header carrying the next page's cursor (BuildingBlocks <c>KeysetPaging</c>, ADR-0097).</summary>
    public const string NextCursorHeader = "X-Next-Cursor";

    /// <summary>The most pages <see cref="GetListAsync{T}"/> follows — a runaway guard, not a product limit.</summary>
    public const int MaxFollowedPages = 25;

    /// <summary>One page of a keyset-paged list; <see cref="NextCursor"/> is null on the last page.</summary>
    public sealed record Page<T>(List<T> Items, string? NextCursor);

    /// <summary>
    /// Fetches ONE page (audit E12, ADR-0097): pass the previous page's <see cref="Page{T}.NextCursor"/> to continue.
    /// <paramref name="path"/> may already carry a query string.
    /// </summary>
    public async Task<Page<T>> GetPageAsync<T>(string path, string? cursor = null, int? limit = null)
    {
        var url = path;
        if (limit is { } l)
        {
            url += (url.Contains('?') ? "&" : "?") + $"limit={l}";
        }

        if (!string.IsNullOrEmpty(cursor))
        {
            url += (url.Contains('?') ? "&" : "?") + $"cursor={Uri.EscapeDataString(cursor)}";
        }

        var client = await ClientAsync();
        using var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var items = await response.Content.ReadFromJsonAsync<List<T>>() ?? [];
        var next = response.Headers.TryGetValues(NextCursorHeader, out var values) ? values.FirstOrDefault() : null;
        return new Page<T>(items, string.IsNullOrEmpty(next) ? null : next);
    }

    /// <summary>
    /// Every row of a paged list, following the cursors (up to <see cref="MaxFollowedPages"/> pages). For the many
    /// dropdown/lookup loads that need the whole set; a screen that shows a long table uses
    /// <see cref="GetPageAsync{T}"/> and a "Load more" button instead.
    /// </summary>
    public async Task<List<T>> GetListAsync<T>(string path)
    {
        var all = new List<T>();
        string? cursor = null;
        for (var page = 0; page < MaxFollowedPages; page++)
        {
            var result = await GetPageAsync<T>(path, cursor);
            all.AddRange(result.Items);
            cursor = result.NextCursor;
            if (cursor is null)
            {
                break;
            }
        }

        return all;
    }

    public async Task<T?> GetAsync<T>(string path)
    {
        var client = await ClientAsync();
        var response = await client.GetAsync(path);
        if (!response.IsSuccessStatusCode)
        {
            return default;
        }

        return await response.Content.ReadFromJsonAsync<T>();
    }

    public Task<HttpResponseMessage> PutAsync(string path, object body) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body) });

    public Task<HttpResponseMessage> DeleteAsync(string path) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, path));

    public async Task<HttpResponseMessage> PostFileAsync(string path, Stream content, string fileName, string contentType)
    {
        var client = await ClientAsync();
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", fileName);
        return await client.PostAsync(path, form);
    }

    public Task<HttpResponseMessage> PostAsync(string path, object? body = null, string? idempotencyKey = null) =>
        SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path);
            if (idempotencyKey is not null)
            {
                request.Headers.Add("Idempotency-Key", idempotencyKey);
            }

            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            return request;
        });

    /// <summary>
    /// Sends a mutation; on <c>403 step_up_required</c> runs the step-up dialog loop and re-sends the SAME request (same
    /// body, same Idempotency-Key — the refusal stored nothing). Up to <see cref="MaxStepUpAttempts"/> codes; a wrong
    /// one re-opens the dialog with a message (each counts toward the account lockout server-side).
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build)
    {
        var client = await ClientAsync();
        using (var first = build())
        {
            var response = await client.SendAsync(first);
            if (!await IsStepUpRequiredAsync(response) || !stepUp.HasHost)
            {
                return response;
            }

            string? errorKey = null;
            for (var attempt = 0; attempt < MaxStepUpAttempts; attempt++)
            {
                var code = await stepUp.RequestCodeAsync(errorKey);
                if (code is null)
                {
                    return response; // cancelled: the page shows the 403's message
                }

                using var verify = new HttpRequestMessage(HttpMethod.Post, "/api/identity/mfa/step-up") { Content = JsonContent.Create(new { code }) };
                using var verified = await client.SendAsync(verify);
                if (!verified.IsSuccessStatusCode)
                {
                    errorKey = verified.StatusCode == HttpStatusCode.TooManyRequests ? "StepUp.TooMany" : "StepUp.Wrong";
                    continue;
                }

                using var retry = build();
                var retried = await client.SendAsync(retry);
                if (await IsStepUpRequiredAsync(retried))
                {
                    // Verified, but this gateway replica still held the old session for a moment: ask once more.
                    response.Dispose();
                    response = retried;
                    errorKey = "StepUp.Again";
                    continue;
                }

                response.Dispose();
                await stepUp.CloseAsync();
                return retried;
            }

            await stepUp.CloseAsync();
            return response;
        }
    }

    /// <summary>True for a 403 problem whose <c>errorCode</c> is <see cref="StepUpRequiredCode"/> (the body stays readable).</summary>
    public static async Task<bool> IsStepUpRequiredAsync(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden)
        {
            return false;
        }

        await response.Content.LoadIntoBufferAsync();
        try
        {
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return problem.RootElement.ValueKind == JsonValueKind.Object
                && problem.RootElement.TryGetProperty("errorCode", out var errorCode)
                && errorCode.ValueKind == JsonValueKind.String
                && errorCode.GetString() == StepUpRequiredCode;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
