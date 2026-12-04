using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auction.IntegrationTests.Database;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Auction.IntegrationTests.Api;

/// <summary>
/// The Admin area's assistant routes (ADR-0008) against a stand-in for the assistant service: who may ask, what the
/// service is told about the asker, and how a missing or failing service is reported.
/// </summary>
public sealed class AssistantApiTests(MigratedDatabase db)
{
    private const string Token = "assistant-token-for-tests-0123456789";
    private const string Password = "assistant-admin-pass";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_staff_admins_question_reaches_the_service_with_their_id_and_session()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(Settings(service.Address));
        var (admin, id) = await StaffAdminAsync(api);

        using var shown = await admin.GetAsync(new Uri("/api/v1/admin/assistant", UriKind.Relative), Ct);
        using var asked = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Is the site healthy?" }, Ct);
        var turn = (await asked.JsonAsync()).GetProperty("turnId").GetGuid();
        using var read = await admin.GetAsync(new Uri($"/api/v1/admin/assistant/turns/{turn}?after=0", UriKind.Relative), Ct);
        using var confirmed = await admin.PostAsJsonAsync(
            $"/api/v1/admin/assistant/turns/{turn}/confirm", new { confirmId = Guid.NewGuid(), accept = true }, Ct);
        using var forgot = await admin.DeleteAsync(new Uri("/api/v1/admin/assistant/conversation", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        Assert.True((await shown.JsonAsync()).GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("answer", (await read.JsonAsync()).GetProperty("events")[0].GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, forgot.StatusCode);

        var start = service.Requests.Single(r => r.Method == "POST" && r.Path == "/turns");
        Assert.Equal($"Bearer {Token}", start.Authorization);
        Assert.Equal(id, start.Body.GetProperty("userId").GetGuid());
        Assert.Equal("Is the site healthy?", start.Body.GetProperty("question").GetString());
        Assert.False(string.IsNullOrEmpty(start.Body.GetProperty("sessionCookie").GetString()));
        Assert.Contains(service.Requests, r => r.Path == $"/turns/{turn}" && r.Query == $"?userId={id}&after=0");
        Assert.Contains(service.Requests, r => r.Path == $"/turns/{turn}/confirm" && r.Body.GetProperty("userId").GetGuid() == id);
        Assert.Contains(service.Requests, r => r.Method == "DELETE" && r.Path == $"/conversations/{id}");
    }

    [Fact]
    public async Task A_visitor_admin_is_not_shown_the_assistant_by_default()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(Settings(service.Address));
        var visitor = await api.SignUpAsync(role: "admin");

        using var shown = await visitor.Http.GetAsync(new Uri("/api/v1/admin/assistant", UriKind.Relative), Ct);
        using var asked = await visitor.Http.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);

        await shown.AssertProblemAsync(HttpStatusCode.NotFound, "not_found");
        await asked.AssertProblemAsync(HttpStatusCode.NotFound, "not_found");
        Assert.DoesNotContain(service.Requests, r => r.Path == "/turns");
    }

    [Fact]
    public async Task Opening_access_to_admins_lets_a_visitor_admin_ask()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(new Dictionary<string, string>(Settings(service.Address)) { ["Api:AssistantAccess"] = "admins" });
        var visitor = await api.SignUpAsync(role: "admin");

        using var asked = await visitor.Http.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);

        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
    }

    [Fact]
    public async Task A_user_who_is_not_an_admin_gets_not_found()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(new Dictionary<string, string>(Settings(service.Address)) { ["Api:AssistantAccess"] = "admins" });
        var user = await api.SignUpAsync();

        using var asked = await user.Http.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);

        await asked.AssertProblemAsync(HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Questions_past_the_hourly_limit_are_rate_limited()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(new Dictionary<string, string>(Settings(service.Address)) { ["Api:AssistantQuestionsPerHour"] = "2" });
        var (admin, _) = await StaffAdminAsync(api);

        for (var question = 0; question < 2; question++)
        {
            using var allowed = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);
            Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        }

        using var refused = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);

        await refused.AssertProblemAsync(HttpStatusCode.TooManyRequests, "assistant_rate_limited");
        Assert.NotNull(refused.Headers.RetryAfter);
    }

    [Fact]
    public async Task A_question_over_2000_characters_is_refused()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(Settings(service.Address));
        var (admin, _) = await StaffAdminAsync(api);

        using var asked = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = new string('x', 2_001) }, Ct);

        await asked.AssertProblemAsync(HttpStatusCode.UnprocessableEntity, "validation_failed");
    }

    [Fact]
    public async Task An_unreachable_service_is_reported_unavailable()
    {
        await using var api = await db.ApiWithAsync(Settings(new Uri($"http://127.0.0.1:{FreePort()}/")));
        var (admin, _) = await StaffAdminAsync(api);

        using var shown = await admin.GetAsync(new Uri("/api/v1/admin/assistant", UriKind.Relative), Ct);
        using var asked = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);

        Assert.False((await shown.JsonAsync()).GetProperty("enabled").GetBoolean());
        await asked.AssertProblemAsync(HttpStatusCode.ServiceUnavailable, "assistant_unavailable");
    }

    [Fact]
    public async Task The_services_refusals_reach_the_admin_with_their_codes()
    {
        await using var service = await StandIn.StartAsync(startStatus: StatusCodes.Status409Conflict);
        await using var api = await db.ApiWithAsync(Settings(service.Address));
        var (admin, _) = await StaffAdminAsync(api);

        using var asked = await admin.PostAsJsonAsync("/api/v1/admin/assistant/turns", new { question = "Hi" }, Ct);
        using var missing = await admin.GetAsync(new Uri($"/api/v1/admin/assistant/turns/{StandIn.Missing}?after=0", UriKind.Relative), Ct);

        await asked.AssertProblemAsync(HttpStatusCode.Conflict, "turn_in_progress");
        await missing.AssertProblemAsync(HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Without_a_token_the_assistant_is_disabled()
    {
        await using var service = await StandIn.StartAsync();
        await using var api = await db.ApiWithAsync(new Dictionary<string, string> { ["Api:AssistantAddress"] = service.Address.ToString() });
        var (admin, _) = await StaffAdminAsync(api);

        using var shown = await admin.GetAsync(new Uri("/api/v1/admin/assistant", UriKind.Relative), Ct);

        await shown.AssertProblemAsync(HttpStatusCode.NotFound, "not_found");
    }

    private static Dictionary<string, string> Settings(Uri address) => new()
    {
        ["Api:AssistantAddress"] = address.ToString(),
        ["Api:AssistantToken"] = Token,
    };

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

    private sealed record Received(string Method, string Path, string Query, string Authorization, JsonElement Body);

    /// <summary>Answers like the assistant service and records every request it receives.</summary>
    private sealed class StandIn(WebApplication app, Uri address, ConcurrentQueue<Received> requests) : IAsyncDisposable
    {
        public static readonly Guid Missing = Guid.NewGuid();

        public Uri Address => address;

        public IReadOnlyCollection<Received> Requests => requests;

        public static async Task<StandIn> StartAsync(int startStatus = StatusCodes.Status202Accepted)
        {
            var requests = new ConcurrentQueue<Received>();
            var app = WebApplication.CreateBuilder().Build();
            app.Use(async (http, next) =>
            {
                var body = http.Request.HasJsonContentType()
                    ? await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted)
                    : default;
                requests.Enqueue(new Received(
                    http.Request.Method, http.Request.Path.Value ?? "", http.Request.QueryString.Value ?? "", http.Request.Headers.Authorization.ToString(), body));
                await next(http);
            });
            app.MapGet("/health", () => Results.Ok());
            app.MapPost("/turns", () => startStatus == StatusCodes.Status202Accepted
                ? Results.Json(new { turnId = Guid.NewGuid() }, statusCode: startStatus)
                : Results.Problem(statusCode: startStatus));
            app.MapGet("/turns/{id:guid}", (Guid id) => id == Missing
                ? Results.NotFound()
                : Results.Ok(new { events = new[] { new { seq = 1, kind = "answer", text = "All healthy.", confirmId = (Guid?)null } }, done = true }));
            app.MapPost("/turns/{id:guid}/confirm", () => Results.NoContent());
            app.MapDelete("/conversations/{userId:guid}", () => Results.NoContent());
            var address = new Uri($"http://127.0.0.1:{FreePort()}/");
            app.Urls.Add(address.ToString());
            await app.StartAsync(Ct);
            return new StandIn(app, address, requests);
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync(Ct);
            await app.DisposeAsync();
        }
    }
}
