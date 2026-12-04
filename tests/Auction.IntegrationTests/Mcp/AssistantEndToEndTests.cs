using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auction.IntegrationTests.Api;
using Auction.IntegrationTests.Database;
using Auction.Ops;
using Auction.Ops.Assistant;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;

namespace Auction.IntegrationTests.Mcp;

/// <summary>
/// A whole question through the Admin area's assistant (ADR-0008): the API relays it to the assistant service, whose
/// model (scripted here) calls the real MCP tools, which call the API back with the asking admin's session. The admin
/// confirms in the panel, and the audit names them.
/// </summary>
public sealed class AssistantEndToEndTests(MigratedDatabase db)
{
    private const string Token = "assistant-token-for-tests-0123456789";
    private const string Password = "end-to-end-admin-pass";
    private const string Reason = "End-to-end assistant test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_question_suspends_an_auction_as_the_asking_admin_after_they_confirm()
    {
        await using var site = await SiteAsync();
        var auctionId = await (await site.Api.SignUpAsync()).PublishedAsync();
        site.Model.Suspend(auctionId, "Suspended it.");
        var (admin, adminId) = await StaffAdminAsync(site.Api);

        var turn = await AskAsync(admin, $"Suspend auction {auctionId}");
        var confirm = await UntilAsync(admin, turn, "confirm");
        Assert.Contains("Suspend", confirm.GetProperty("text").GetString(), StringComparison.Ordinal);
        using (var confirmed = await admin.PostAsJsonAsync(
            $"/api/v1/admin/assistant/turns/{turn}/confirm", new { confirmId = confirm.GetProperty("confirmId").GetGuid(), accept = true }, Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        }

        var answer = await UntilAsync(admin, turn, "answer");

        Assert.Equal("Suspended it.", answer.GetProperty("text").GetString());
        Assert.Equal("suspended", await StatusAsync(admin, auctionId), StringComparer.OrdinalIgnoreCase);
        var actor = await db.ScalarAsync<Guid?>(
            MigratedDatabase.Migrator, "SELECT admin_id FROM admin_audit WHERE target_id = $1 AND action = 'suspend'", auctionId);
        Assert.Equal(adminId, actor);
    }

    [Fact]
    public async Task A_declined_confirmation_changes_nothing()
    {
        await using var site = await SiteAsync();
        var auctionId = await (await site.Api.SignUpAsync()).PublishedAsync();
        site.Model.Suspend(auctionId, "Left it alone.");
        var (admin, _) = await StaffAdminAsync(site.Api);

        var turn = await AskAsync(admin, $"Suspend auction {auctionId}");
        var confirm = await UntilAsync(admin, turn, "confirm");
        using (var declined = await admin.PostAsJsonAsync(
            $"/api/v1/admin/assistant/turns/{turn}/confirm", new { confirmId = confirm.GetProperty("confirmId").GetGuid(), accept = false }, Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, declined.StatusCode);
        }

        _ = await UntilAsync(admin, turn, "answer");

        Assert.Equal("active", await StatusAsync(admin, auctionId), StringComparer.OrdinalIgnoreCase);
    }

    private async Task<Site> SiteAsync()
    {
        var address = new Uri($"http://127.0.0.1:{FreePort()}/");
        var api = await db.ApiWithAsync(new Dictionary<string, string>
        {
            ["Api:AssistantAddress"] = address.ToString(),
            ["Api:AssistantToken"] = Token,
        });
        var model = new ScriptedModel();
        var service = AssistantServer.Build(
            Token,
            _ => new Conversations(
                model,
                (session, confirm, ct) => McpToolSet.CreateAsync(api.Anonymous(handleCookies: false), session, confirm, ct),
                new AssistantLimits(PollWait: TimeSpan.FromSeconds(1)),
                new ChatLimits(),
                TimeProvider.System),
            []);
        service.Urls.Add(address.ToString());
        await service.StartAsync(Ct);
        return new Site(api, service, model);
    }

    private static async Task<Guid> AskAsync(HttpClient admin, string question)
    {
        using var asked = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        return (await asked.JsonAsync()).GetProperty("turnId").GetGuid();
    }

    private static async Task<JsonElement> UntilAsync(HttpClient admin, Guid turn, string kind)
    {
        var after = 0;
        for (var poll = 0; poll < 60; poll++)
        {
            var page = await admin.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/admin/assistant/turns/{turn}?after={after}", UriKind.Relative), Ct);
            foreach (var e in page.GetProperty("events").EnumerateArray())
            {
                after = e.GetProperty("seq").GetInt32();
                if (e.GetProperty("kind").GetString() == kind)
                {
                    return e;
                }

                Assert.NotEqual("error", e.GetProperty("kind").GetString());
            }
        }

        throw new TimeoutException($"No {kind} event.");
    }

    private static async Task<string?> StatusAsync(HttpClient http, Guid auctionId) =>
        (await http.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/auctions/{auctionId}", UriKind.Relative), Ct)).GetProperty("status").GetString();

    private async Task<(HttpClient Http, Guid Id)> StaffAdminAsync(ApiHost api)
    {
        var (http, response) = await api.SignInAsync(await db.InsertPasswordAccountAsync("admin", Password), Password);
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (http, (await response.JsonAsync()).GetProperty("id").GetGuid());
        }
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed class Site(ApiHost api, WebApplication service, ScriptedModel model) : IAsyncDisposable
    {
        public ApiHost Api => api;

        public ScriptedModel Model => model;

        public async ValueTask DisposeAsync()
        {
            await service.StopAsync(Ct);
            await service.DisposeAsync();
            await api.DisposeAsync();
        }
    }

    /// <summary>A model that calls suspend_auction once, then answers with the text it was given.</summary>
    private sealed class ScriptedModel : IChatClient
    {
        private readonly Queue<ChatResponse> script = new();

        public void Suspend(Guid auctionId, string answer)
        {
            script.Enqueue(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(
                "call-1", "suspend_auction", new Dictionary<string, object?> { ["auctionId"] = auctionId.ToString(), ["reason"] = Reason })])));
            script.Enqueue(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(script.TryDequeue(out var next) ? next : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
