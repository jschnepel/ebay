using System.Net;
using System.Net.Http.Headers;
using Auction.Mcp;

namespace Auction.UnitTests.Mcp;

/// <summary>The admin API client (ADR-0006): sign-in, one re-sign-in, bounded 503 retries and Problem Details as errors.</summary>
public sealed class AdminApiTests
{
    private const string Ok = """{"ok":true}""";

    [Fact]
    public async Task The_first_call_signs_in_then_sends_the_request()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.OK, Ok);

        var result = await Api(handler).GetAsync("/api/v1/admin/health", TestContext.Current.CancellationToken);

        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(["/api/v1/account/sign-in", "/api/v1/admin/health"], handler.Requests.Select(r => r.Path));
        Assert.Contains("operator@auction.test", handler.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_401_signs_in_again_once_and_repeats_the_request()
    {
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.Unauthorized).Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.OK, Ok);

        var result = await Api(handler).GetAsync("/api/v1/admin/kpis", TestContext.Current.CancellationToken);

        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task A_404_from_an_admin_route_after_the_session_ended_signs_in_again_once()
    {
        // Admin routes answer a lost session with 404, to stay hidden; the account route says 401.
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.OK, "{}")
            .Then(HttpStatusCode.NotFound, """{"code":"not_found","title":"Not found."}""")
            .Then(HttpStatusCode.Unauthorized)
            .Then(HttpStatusCode.OK, "{}")
            .Then(HttpStatusCode.OK, Ok);

        var result = await Api(handler).GetAsync("/api/v1/admin/health", TestContext.Current.CancellationToken);

        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(
            ["/api/v1/account/sign-in", "/api/v1/admin/health", "/api/v1/account/me", "/api/v1/account/sign-in", "/api/v1/admin/health"],
            handler.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task A_404_from_an_admin_route_with_a_live_session_is_not_found()
    {
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.OK, "{}")
            .Then(HttpStatusCode.NotFound, """{"code":"not_found","title":"No such user."}""")
            .Then(HttpStatusCode.OK, "{}");

        var error = await Assert.ThrowsAsync<AdminApiException>(() =>
            Api(handler).GetAsync($"/api/v1/admin/users/{Guid.Empty}", TestContext.Current.CancellationToken));

        Assert.Equal((404, "not_found"), (error.Status, error.Code));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task A_second_401_after_signing_in_again_throws_AdminApiException_401()
    {
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.Unauthorized).Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.Unauthorized);

        var error = await Assert.ThrowsAsync<AdminApiException>(() => Api(handler).GetAsync("/api/v1/admin/kpis", TestContext.Current.CancellationToken));

        Assert.Equal(401, error.Status);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task A_503_is_retried_three_times_with_the_same_idempotency_key()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, "{}");
        for (var i = 0; i < 4; i++)
        {
            handler.Then(HttpStatusCode.ServiceUnavailable, retryAfter: TimeSpan.FromSeconds(30));
        }

        var error = await Assert.ThrowsAsync<AdminApiException>(() =>
            Api(handler).SendAsync(HttpMethod.Post, "/api/v1/admin/demo/reset", null, TestContext.Current.CancellationToken));

        Assert.Equal(503, error.Status);
        var posts = handler.Requests.Where(r => r.Path == "/api/v1/admin/demo/reset").ToList();
        Assert.Equal(4, posts.Count);
        Assert.Single(posts.Select(r => r.IdempotencyKey).Distinct());
        Assert.NotNull(posts[0].IdempotencyKey);
    }

    [Fact]
    public async Task Separate_writes_send_different_idempotency_keys()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.NoContent).Then(HttpStatusCode.NoContent);
        var api = Api(handler);

        await api.SendAsync(HttpMethod.Post, "/api/v1/admin/simulator/live", null, TestContext.Current.CancellationToken);
        await api.SendAsync(HttpMethod.Post, "/api/v1/admin/simulator/live", null, TestContext.Current.CancellationToken);

        Assert.NotEqual(handler.Requests[1].IdempotencyKey, handler.Requests[2].IdempotencyKey);
    }

    [Fact]
    public async Task Problem_details_become_AdminApiException_with_the_api_code()
    {
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.OK, "{}")
            .Then(HttpStatusCode.Conflict, """{"title":"A reset is already on its way.","status":409,"code":"reset_pending"}""");

        var error = await Assert.ThrowsAsync<AdminApiException>(() =>
            Api(handler).SendAsync(HttpMethod.Post, "/api/v1/admin/demo/reset", null, TestContext.Current.CancellationToken));

        Assert.Equal((409, "reset_pending", "A reset is already on its way."), (error.Status, error.Code, error.Detail));
    }

    [Fact]
    public async Task A_refused_connection_is_an_AdminApiException_with_status_0()
    {
        var handler = new ScriptedHandler().ThenThrow();

        var error = await Assert.ThrowsAsync<AdminApiException>(() => Api(handler).GetAsync("/api/v1/admin/health", TestContext.Current.CancellationToken));

        Assert.Equal((0, "api_unreachable"), (error.Status, error.Code));
    }

    [Theory]
    [InlineData(30, 5)]
    [InlineData(2, 2)]
    [InlineData(null, 1)]
    public void Retry_after_is_capped_at_five_seconds_and_defaults_to_one(int? header, int expected)
    {
        var retryAfter = header is { } seconds ? new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) : null;

        var wait = AdminApiLimits.RetryWait(retryAfter, DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.FromSeconds(expected), wait);
    }

    [Fact]
    public async Task Requests_stay_under_the_path_the_api_is_served_at()
    {
        // A site under PATH_BASE serves its API there too, not at the host's root.
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, "{}").Then(HttpStatusCode.OK, Ok);
        var settings = new McpSettings(new Uri("http://api.test/projects/auction/"), "operator@auction.test", "operator-pass");
        using var api = new AdminApi(
            new HttpClient(handler) { BaseAddress = settings.ApiBaseUrl }, settings, new AdminApiLimits(MaxRetryWait: TimeSpan.Zero), TimeProvider.System);

        _ = await api.GetAsync("/api/v1/admin/health?x=1", TestContext.Current.CancellationToken);

        Assert.Equal(["/projects/auction/api/v1/account/sign-in", "/projects/auction/api/v1/admin/health?x=1"], handler.Requests.Select(r => r.Path));
    }

    private static AdminApi Api(ScriptedHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("http://api.test") },
        new McpSettings(new Uri("http://api.test"), "operator@auction.test", "operator-pass"),
        new AdminApiLimits(MaxRetryWait: TimeSpan.Zero),
        TimeProvider.System);
}
