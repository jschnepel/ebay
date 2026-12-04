using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Auction.Mcp;
using Auction.Ops;
using Auction.Ops.Assistant;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace Auction.UnitTests.Ops;

/// <summary>
/// The assistant service (ADR-0008) over HTTP: every route but the health check needs the shared token, and an admin's
/// turn is started, read and confirmed by that admin's id only.
/// </summary>
public sealed class AssistantServerTests
{
    private const string Token = "assistant-token-for-tests-0123456789";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Requests_without_the_token_are_refused()
    {
        await using var server = await StartAsync(new ScriptedChatClient());
        using var anonymous = new HttpClient { BaseAddress = server.Address };
        using var wrong = Client(server.Address, "not-the-token-but-long-enough");

        using var health = await anonymous.GetAsync(new Uri("health", UriKind.Relative), Ct);
        using var noToken = await anonymous.PostAsJsonAsync("turns", new { userId = Guid.NewGuid(), sessionCookie = "c", question = "Hi" }, Ct);
        using var wrongToken = await wrong.DeleteAsync(new Uri($"conversations/{Guid.NewGuid()}", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
    }

    [Fact]
    public async Task A_turn_is_started_read_and_confirmed_over_http()
    {
        var model = new ScriptedChatClient().ThenCall("suspend_auction").ThenSay("Suspended.");
        await using var server = await StartAsync(model);
        using var http = Client(server.Address, Token);
        var admin = Guid.NewGuid();

        using var started = await http.PostAsJsonAsync("turns", new { userId = admin, sessionCookie = "cookie", question = "Suspend it" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var turn = (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("turnId").GetGuid();

        var confirm = await UntilAsync(http, admin, turn, e => e.GetProperty("kind").GetString() == "confirm");
        using var confirmed = await http.PostAsJsonAsync(
            $"turns/{turn}/confirm", new { userId = admin, confirmId = confirm.GetProperty("confirmId").GetGuid(), accept = true }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        var answer = await UntilAsync(http, admin, turn, e => e.GetProperty("kind").GetString() == "answer");

        Assert.Equal("Suspended.", answer.GetProperty("text").GetString());
        using var again = await http.PostAsJsonAsync("turns", new { userId = admin, sessionCookie = "cookie", question = "Thanks" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
    }

    [Fact]
    public async Task Another_admins_turn_is_not_found()
    {
        await using var server = await StartAsync(new ScriptedChatClient().ThenSay("Hi."));
        using var http = Client(server.Address, Token);
        using var started = await http.PostAsJsonAsync("turns", new { userId = Guid.NewGuid(), sessionCookie = "cookie", question = "Hello" }, Ct);
        var turn = (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("turnId").GetGuid();

        using var read = await http.GetAsync(new Uri($"turns/{turn}?userId={Guid.NewGuid()}&after=0", UriKind.Relative), Ct);
        using var confirm = await http.PostAsJsonAsync($"turns/{turn}/confirm", new { userId = Guid.NewGuid(), confirmId = Guid.NewGuid(), accept = true }, Ct);

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, confirm.StatusCode);
    }

    [Fact]
    public async Task A_question_without_a_session_is_refused()
    {
        await using var server = await StartAsync(new ScriptedChatClient());
        using var http = Client(server.Address, Token);

        using var response = await http.PostAsJsonAsync("turns", new { userId = Guid.NewGuid(), sessionCookie = "", question = "Hello" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<JsonElement> UntilAsync(HttpClient http, Guid admin, Guid turn, Func<JsonElement, bool> match)
    {
        var after = 0;
        for (var poll = 0; poll < 100; poll++)
        {
            var page = await http.GetFromJsonAsync<JsonElement>(new Uri($"turns/{turn}?userId={admin}&after={after}", UriKind.Relative), Ct);
            foreach (var e in page.GetProperty("events").EnumerateArray())
            {
                if (match(e))
                {
                    return e;
                }

                after = e.GetProperty("seq").GetInt32();
            }
        }

        throw new TimeoutException("The event never came.");
    }

    private static HttpClient Client(Uri address, string token) => new()
    {
        BaseAddress = address,
        DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
    };

    private static async Task<Running> StartAsync(IChatClient model)
    {
        var app = AssistantServer.Build(
            Token,
            _ => new Conversations(model, ToolsAsync, new AssistantLimits(PollWait: TimeSpan.FromMilliseconds(200)), new ChatLimits(), TimeProvider.System),
            []);
        var address = new Uri($"http://127.0.0.1:{FreePort()}/");
        app.Urls.Add(address.ToString());
        await app.StartAsync(Ct);
        return new Running(app, address);
    }

    private static Task<IToolSet> ToolsAsync(
        DelegatedSession session, Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> confirm, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AITool[] tools =
        [
            AIFunctionFactory.Create(
                async (CancellationToken ct) =>
                {
                    var result = await confirm(new ElicitRequestParams { Message = $"Suspend it? ({session.Cookie})" }, ct);
                    return result.IsAccepted ? "Suspended." : "Not done.";
                },
                "suspend_auction"),
        ];
        return Task.FromResult<IToolSet>(new Set(tools));
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed class Set(IReadOnlyList<AITool> tools) : IToolSet
    {
        public IReadOnlyList<AITool> Tools => tools;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Running(WebApplication app, Uri address) : IAsyncDisposable
    {
        public Uri Address => address;

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }
}
