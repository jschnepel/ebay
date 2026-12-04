using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Auction.Api.Accounts;
using Auction.Api.Caching;
using Auction.Api.Hosting;

namespace Auction.Api.Admin;

public sealed record AssistantQuestion(string? Question);

public sealed record AssistantConfirm(Guid ConfirmId, bool Accept);

/// <summary>Whether the Admin area shows the assistant: it is configured, this admin may use it, and its service answers.</summary>
public sealed record AssistantView(bool Enabled);

/// <summary>
/// The Admin area's assistant (ADR-0008): the only way to the internal assistant service, which answers with the asking
/// admin's own session. Staff admins may ask unless <see cref="ApiOptions.AssistantAccess"/> opens it to every admin;
/// to anyone else, and when it isn't configured, every route is the admin area's usual 404. Each admin may ask
/// <see cref="ApiOptions.AssistantQuestionsPerHour"/> questions an hour.
/// </summary>
internal sealed class AssistantRelay(HttpClient http, ApiOptions options, SharedCounters counters)
{
    public const int MaxQuestionLength = 2_000;

    // Longer than the service's 15-second long poll, so a quiet turn answers empty instead of timing out.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(2);

    public static void Configure(IServiceProvider services, HttpClient http)
    {
        var options = services.GetRequiredService<ApiOptions>();
        http.BaseAddress = options.AssistantAddress;
        http.Timeout = CallTimeout;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AssistantToken);
    }

    /// <summary>Whether this admin may use the assistant; when false its routes answer 404.</summary>
    public bool Allows(ClaimsPrincipal user) =>
        options.AssistantAddress is not null
        && options.AssistantToken.Length > 0
        && (user.KindOf() == AccountKinds.Admin
            || (user.KindOf() == AccountKinds.VisitorAdmin && string.Equals(options.AssistantAccess, "admins", StringComparison.OrdinalIgnoreCase)));

    public async Task<AssistantView> ViewAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HealthTimeout);
        var (status, _) = await SendAsync(HttpMethod.Get, "health", null, timeout.Token);
        return new AssistantView(status == HttpStatusCode.OK);
    }

    public async Task<IResult> AskAsync(AssistantQuestion body, HttpContext context)
    {
        var question = body.Question?.Trim() ?? "";
        if (question.Length is 0 or > MaxQuestionLength)
        {
            return Problems.Validation(new Dictionary<string, string[]> { ["question"] = [$"1 to {MaxQuestionLength} characters"] });
        }

        var userId = context.User.UserIdOf()!.Value.Value;
        var (count, retryAfter) = await counters.IncrementAsync($"assistant:{userId}", TimeSpan.FromHours(1));
        if (count > options.AssistantQuestionsPerHour)
        {
            context.Response.Headers.RetryAfter = RateLimits.Seconds(retryAfter);
            return Problems.Of(StatusCodes.Status429TooManyRequests, "assistant_rate_limited", "You've asked the assistant a lot this hour; try again later.");
        }

        // The admin's own session goes with the question, so the assistant can do exactly what they can and no more.
        var session = context.Request.Cookies[ApiHosting.SessionCookie] ?? "";
        var (status, answer) = await SendAsync(HttpMethod.Post, "turns", new { userId, sessionCookie = session, question }, context.RequestAborted);
        return status switch
        {
            HttpStatusCode.Accepted when answer is { } started => TypedResults.Json(started, statusCode: StatusCodes.Status202Accepted),
            HttpStatusCode.Conflict => Problems.Of(StatusCodes.Status409Conflict, "turn_in_progress", "Wait for the answer to your last question."),
            HttpStatusCode.ServiceUnavailable when answer is not null =>
                Problems.Of(StatusCodes.Status503ServiceUnavailable, "assistant_busy", "The assistant is busy; try again shortly."),
            _ => Unavailable(),
        };
    }

    public async Task<IResult> ReadAsync(Guid turnId, int? after, HttpContext context)
    {
        var userId = context.User.UserIdOf()!.Value.Value;
        var (status, page) = await SendAsync(
            HttpMethod.Get, $"turns/{turnId}?userId={userId}&after={Math.Max(after ?? 0, 0)}", null, context.RequestAborted);
        return Relayed(status, page);
    }

    public async Task<IResult> ConfirmAsync(Guid turnId, AssistantConfirm body, HttpContext context)
    {
        var userId = context.User.UserIdOf()!.Value.Value;
        var (status, answer) = await SendAsync(
            HttpMethod.Post, $"turns/{turnId}/confirm", new { userId, confirmId = body.ConfirmId, accept = body.Accept }, context.RequestAborted);
        return Relayed(status, answer);
    }

    public async Task<IResult> ForgetAsync(HttpContext context)
    {
        var userId = context.User.UserIdOf()!.Value.Value;
        var (status, answer) = await SendAsync(HttpMethod.Delete, $"conversations/{userId}", null, context.RequestAborted);
        return Relayed(status, answer);
    }

    private static IResult Relayed(HttpStatusCode status, JsonElement? body) => status switch
    {
        HttpStatusCode.OK when body is { } found => TypedResults.Ok(found),
        HttpStatusCode.NoContent => TypedResults.NoContent(),
        HttpStatusCode.NotFound => Problems.Of(StatusCodes.Status404NotFound, "not_found", "That conversation has ended; ask again."),
        _ => Unavailable(),
    };

    private static IResult Unavailable() =>
        Problems.Of(StatusCodes.Status503ServiceUnavailable, "assistant_unavailable", "The assistant can't be reached right now.");

    // The status and JSON body, or 503 when the service can't be reached in time.
    private async Task<(HttpStatusCode Status, JsonElement? Body)> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            return (response.StatusCode, Parse(text));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return (HttpStatusCode.ServiceUnavailable, null);
        }
    }

    private static JsonElement? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The assistant's routes inside the admin group, so they share its admin check and write rate limit.</summary>
internal static class AssistantEndpoints
{
    public static RouteGroupBuilder MapAssistant(this RouteGroupBuilder admin)
    {
        var assistant = admin.MapGroup("/assistant").AddEndpointFilter(AllowedAsync);
        assistant.MapGet("", async (AssistantRelay relay, CancellationToken cancellationToken) => TypedResults.Ok(await relay.ViewAsync(cancellationToken)))
            .Produces<AssistantView>();
        assistant.MapPost("/turns", (AssistantQuestion body, AssistantRelay relay, HttpContext http) => relay.AskAsync(body, http))
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        assistant.MapGet("/turns/{turnId:guid}", (Guid turnId, int? after, AssistantRelay relay, HttpContext http) => relay.ReadAsync(turnId, after, http))
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        assistant.MapPost("/turns/{turnId:guid}/confirm", (Guid turnId, AssistantConfirm body, AssistantRelay relay, HttpContext http) =>
            relay.ConfirmAsync(turnId, body, http)).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        assistant.MapDelete("/conversation", (AssistantRelay relay, HttpContext http) => relay.ForgetAsync(http))
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return admin;
    }

    private static async ValueTask<object?> AllowedAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.RequestServices.GetRequiredService<AssistantRelay>().Allows(context.HttpContext.User)
            ? await next(context)
            : Problems.Of(StatusCodes.Status404NotFound, "not_found", "Not found.");
}
