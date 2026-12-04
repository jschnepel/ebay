using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OllamaSharp;

namespace Auction.Ops.Assistant;

/// <summary>
/// <c>auction-ops serve</c>: the admin assistant's service (ADR-0008). Only the API calls it, on the internal network,
/// and every route but <c>/health</c> needs the shared token as a bearer token. The API has already checked that the
/// caller is an admin allowed to ask; the service keeps each admin's conversation apart by their id.
/// </summary>
internal static class AssistantServer
{
    public const string TokenVariable = "ASSISTANT_TOKEN";

    /// <summary>The shortest token accepted, so a placeholder can't protect the service by accident.</summary>
    public const int MinTokenLength = 16;

    private const char UrlSeparator = '/';

    private static readonly char[] PortSeparators = [';', ','];

    /// <summary>
    /// Serves until shut down, with the token, AUCTION_API_URL, OLLAMA_URL and OPS_MODEL from the environment; exit
    /// code 2 when the token or the API's address is missing.
    /// </summary>
    public static async Task<int> ServeAsync(string[] args)
    {
        var token = Environment.GetEnvironmentVariable(TokenVariable) ?? "";
        if (token.Length < MinTokenLength
            || !Uri.TryCreate(Environment.GetEnvironmentVariable("AUCTION_API_URL"), UriKind.Absolute, out var api))
        {
            await Console.Error.WriteLineAsync($"Set AUCTION_API_URL and {TokenVariable} (at least {MinTokenLength} characters).");
            return 2;
        }

        OpsSettings settings;
        try
        {
            settings = OpsSettings.FromEnvironment(Environment.GetEnvironmentVariable);
        }
        catch (InvalidOperationException e)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return 2;
        }

        await using var app = Build(token, services => Create(services, settings, WithTrailingSlash(api)), args);
        await app.RunAsync();
        return 0;
    }

    /// <summary>The service with <paramref name="conversations"/> answering; the caller adds the URLs and runs it.</summary>
    public static WebApplication Build(string token, Func<IServiceProvider, Conversations> conversations, string[] args)
    {
        if (token is null || token.Length < MinTokenLength)
        {
            throw new ArgumentException($"The assistant token must have at least {MinTokenLength} characters.", nameof(token));
        }

        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Logging.ClearProviders().AddJsonConsole();
        builder.Services.AddSingleton(new Token(token));
        builder.Services.AddSingleton(conversations);
        builder.Services.AddProblemDetails();

        var app = builder.Build();
        app.MapGet("/health", () => TypedResults.Ok());
        var turns = app.MapGroup("").AddEndpointFilter(RequireTokenAsync);
        turns.MapPost("/turns", Start);
        turns.MapGet("/turns/{turnId:guid}", ReadAsync);
        turns.MapPost("/turns/{turnId:guid}/confirm", Confirm);
        turns.MapDelete("/conversations/{userId:guid}", (Guid userId, Conversations all) =>
        {
            all.Forget(userId);
            return TypedResults.NoContent();
        });
        return app;
    }

    /// <summary><c>auction-ops health</c>: asks the running service whether it is serving (the chiseled image has no curl).</summary>
    public static async Task<int> ProbeAsync()
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(PortSeparators)[0] ?? "8080";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{port}/health"));
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }

    private static Conversations Create(IServiceProvider services, OpsSettings settings, Uri api)
    {
        // The admin's cookie is set on each request by the delegated server, so this client keeps none of its own.
        var http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = api, Timeout = TimeSpan.FromSeconds(30) };
        IChatClient model = new OllamaApiClient(settings.OllamaUrl, settings.Model);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Auction.Ops.Assistant");
        return new Conversations(
            model, (session, confirm, ct) => McpToolSet.CreateAsync(http, session, confirm, ct), new AssistantLimits(), new ChatLimits(), TimeProvider.System, logger);
    }

    // URL paths use "/" on every platform; the trailing one keeps a site's PATH_BASE when paths are resolved against it.
    private static Uri WithTrailingSlash(Uri url) =>
        url.AbsolutePath.EndsWith(UrlSeparator) ? url : new UriBuilder(url) { Path = url.AbsolutePath + UrlSeparator }.Uri;

    private static IResult Start(StartTurn body, Conversations all)
    {
        if (body.UserId == Guid.Empty || string.IsNullOrWhiteSpace(body.SessionCookie) || string.IsNullOrWhiteSpace(body.Question))
        {
            return Problem(StatusCodes.Status400BadRequest, "invalid_turn", "Send the admin's id, their session and a question.");
        }

        return all.Start(body.UserId, body.SessionCookie, body.Question.Trim()) switch
        {
            StartResult.Started started => TypedResults.Accepted($"/turns/{started.TurnId}", new { turnId = started.TurnId }),
            StartResult.InProgress => Problem(StatusCodes.Status409Conflict, "turn_in_progress", "Wait for the answer to your last question."),
            _ => Problem(StatusCodes.Status503ServiceUnavailable, "assistant_busy", "The assistant is busy; try again shortly."),
        };
    }

    private static async Task<IResult> ReadAsync(Guid turnId, Guid userId, int? after, Conversations all, CancellationToken cancellationToken)
    {
        var page = await all.ReadAsync(userId, turnId, after ?? 0, cancellationToken);
        return page is null ? NotFound() : TypedResults.Ok(page);
    }

    private static IResult Confirm(Guid turnId, ConfirmTurn body, Conversations all) =>
        all.Confirm(body.UserId, turnId, body.ConfirmId, body.Accept) ? TypedResults.NoContent() : NotFound();

    private static async ValueTask<object?> RequireTokenAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expected = context.HttpContext.RequestServices.GetRequiredService<Token>().Value;
        var header = context.HttpContext.Request.Headers.Authorization.ToString();
        var given = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : "";
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected))
            ? await next(context)
            : (object)Problem(StatusCodes.Status401Unauthorized, "token_required", "Send the assistant token.");
    }

    private static ProblemHttpResult NotFound() => Problem(StatusCodes.Status404NotFound, "not_found", "No such turn.");

    private static ProblemHttpResult Problem(int status, string code, string detail) =>
        TypedResults.Problem(detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code });

    private sealed record Token(string Value);

    private sealed record StartTurn(Guid UserId, string? SessionCookie, string? Question);

    private sealed record ConfirmTurn(Guid UserId, Guid ConfirmId, bool Accept);
}
