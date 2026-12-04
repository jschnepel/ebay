using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Auction.Mcp;

/// <summary>
/// The server's only way into the system (ADR-0006): HTTP calls to the admin API as the operator account. It signs in
/// on first use and once more when the session is lost, retries a 503 a bounded number of times with the same Idempotency-Key, and
/// turns every refusal into an <see cref="AdminApiException"/> carrying the API's code. With a <see cref="DelegatedSession"/>
/// (ADR-0008) it never signs in: every call carries that admin's session cookie, and a lost session is <c>session_expired</c>.
/// </summary>
internal sealed class AdminApi(HttpClient http, McpSettings settings, AdminApiLimits limits, TimeProvider time, DelegatedSession? delegated = null)
    : IDisposable
{
    public const string SignInPath = "/api/v1/account/sign-in";
    public const string SessionPath = "/api/v1/account/me";
    public const string SessionCookie = "auction_session";

    private const string AdminPrefix = "/api/v1/admin";

    private const string KeyHeader = "Idempotency-Key";
    private const int MaxReSignIns = 1;

    private readonly SemaphoreSlim signInGate = new(1, 1);
    private bool signedIn;

    /// <summary>A read; every admin read answers with a JSON body.</summary>
    public async Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken) =>
        await SendAsync(HttpMethod.Get, pathAndQuery, null, cancellationToken)
            ?? throw new AdminApiException(200, "empty_response", "The API answered without a body.");

    /// <summary>A request with an optional JSON body; null when the API answered without a body.</summary>
    public async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // One key per call, reused by its retries, so a retried write is applied once.
        var key = method == HttpMethod.Get ? null : Guid.NewGuid().ToString();
        for (var signIn = 0; signIn <= MaxReSignIns; signIn++)
        {
            await EnsureSignedInAsync(cancellationToken);
            using var response = await SendWithRetriesAsync(method, path, body, key, cancellationToken);
            if (!await SessionLostAsync(response, path, cancellationToken))
            {
                return await ReadAsync(response, cancellationToken);
            }

            if (delegated is not null)
            {
                // The admin's own session: only they can renew it, by signing in again.
                throw new AdminApiException(401, "session_expired", "The admin's session has ended; they need to sign in again.");
            }

            signedIn = false;
        }

        throw new AdminApiException(401, "unauthorized", "The API refused the operator's session after signing in again.");
    }

    public void Dispose() => signInGate.Dispose();

    private async Task EnsureSignedInAsync(CancellationToken cancellationToken)
    {
        if (delegated is not null)
        {
            return;
        }

        await signInGate.WaitAsync(cancellationToken);
        try
        {
            if (signedIn)
            {
                return;
            }

            var credentials = new { email = settings.OperatorEmail, password = settings.OperatorPassword };
            using var response = await SendOnceAsync(HttpMethod.Post, SignInPath, credentials, key: null, cancellationToken);
            _ = await ReadAsync(response, cancellationToken);
            signedIn = true;
        }
        finally
        {
            signInGate.Release();
        }
    }

    // Admin routes answer a lost session (a newer sign-in, the demo reset) with 404 to stay hidden, so a 404 there
    // is checked against the account route, which says 401 when the session is gone.
    private async Task<bool> SessionLostAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }

        if (response.StatusCode != HttpStatusCode.NotFound || !path.StartsWith(AdminPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        using var session = await SendOnceAsync(HttpMethod.Get, SessionPath, null, key: null, cancellationToken);
        return session.StatusCode == HttpStatusCode.Unauthorized;
    }

    private async Task<HttpResponseMessage> SendWithRetriesAsync(
        HttpMethod method, string path, object? body, string? key, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < limits.MaxServiceRetries; attempt++)
        {
            var response = await SendOnceAsync(method, path, body, key, cancellationToken);
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                return response;
            }

            var wait = AdminApiLimits.RetryWait(response.Headers.RetryAfter, time.GetUtcNow(), limits.RetryCap);
            response.Dispose();
            await Task.Delay(wait, time, cancellationToken);
        }

        // The last try's answer stands, 503 or not.
        return await SendOnceAsync(method, path, body, key, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method, string path, object? body, string? key, CancellationToken cancellationToken)
    {
        // Relative to the base address, which ends with a slash, so a site's PATH_BASE is kept.
        using var request = new HttpRequestMessage(method, new Uri(path.TrimStart('/'), UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonSerializerOptions.Web);
        }

        if (key is not null)
        {
            request.Headers.Add(KeyHeader, key);
        }

        if (delegated?.Cookie is { Length: > 0 } cookie)
        {
            request.Headers.Add("Cookie", $"{SessionCookie}={cookie}");
        }

        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw Unreachable();
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's own timeout, not the caller cancelling.
            throw Unreachable();
        }
    }

    private static AdminApiException Unreachable() => new(0, "api_unreachable", "The auction API did not answer.");

    private static async Task<JsonElement?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return string.IsNullOrWhiteSpace(text) ? null : Parse(text);
        }

        var status = (int)response.StatusCode;
        var problem = string.IsNullOrWhiteSpace(text) ? (JsonElement?)null : TryParse(text);
        var code = problem is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString()!
            : $"http_{status}";
        throw new AdminApiException(status, code, Describe(problem, response));
    }

    private static string Describe(JsonElement? problem, HttpResponseMessage response)
    {
        if (problem is { ValueKind: JsonValueKind.Object } p)
        {
            foreach (var field in (ReadOnlySpan<string>)["detail", "title"])
            {
                if (p.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString()!;
                }
            }
        }

        return response.ReasonPhrase ?? "The API refused the request.";
    }

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static JsonElement? TryParse(string text)
    {
        try
        {
            return Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
