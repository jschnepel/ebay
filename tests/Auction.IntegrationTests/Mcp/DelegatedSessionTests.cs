using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auction.IntegrationTests.Api;
using Auction.IntegrationTests.Database;
using Auction.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Auction.IntegrationTests.Mcp;

/// <summary>
/// The MCP server acting with an admin's own session (ADR-0008): it never signs in, every call is that admin's, and
/// an ended session stops it rather than sending it looking for another.
/// </summary>
public sealed class DelegatedSessionTests(MigratedDatabase db)
{
    private const string Password = "staff-admin-pass-for-tests";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_delegated_server_reads_as_the_admin_whose_cookie_it_carries()
    {
        var api = await db.ApiAsync();
        var (_, cookie) = await StaffAdminAsync(api);
        await using var connection = await ConnectAsync(api, cookie, elicit: null);

        var result = await connection.Client.CallToolAsync("get_health", cancellationToken: Ct);

        Assert.NotEqual(true, result.IsError);
        Assert.Contains("PostgreSQL", Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_delegated_write_is_audited_under_that_admin()
    {
        var api = await db.ApiAsync();
        var auctionId = await (await api.SignUpAsync()).PublishedAsync();
        var (adminId, cookie) = await StaffAdminAsync(api);
        await using var connection = await ConnectAsync(api, cookie, (_, _) => ValueTask.FromResult(new ElicitResult
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) },
        }));

        var result = await connection.Client.CallToolAsync(
            "suspend_auction", new Dictionary<string, object?> { ["auctionId"] = auctionId.ToString(), ["reason"] = "delegated test" }, cancellationToken: Ct);

        Assert.NotEqual(true, result.IsError);
        var actor = await db.ScalarAsync<Guid?>(
            MigratedDatabase.Migrator, "SELECT admin_id FROM admin_audit WHERE target_id = $1 AND action = 'suspend'", auctionId);
        Assert.Equal(adminId, actor);
    }

    [Fact]
    public async Task A_delegated_server_never_signs_in_and_reports_an_ended_session()
    {
        var api = await db.ApiAsync();
        var (_, cookie) = await StaffAdminAsync(api);
        using (var signOut = new HttpRequestMessage(HttpMethod.Post, "/api/v1/account/sign-out"))
        {
            signOut.Headers.Add("Cookie", $"{Session}={cookie}");
            using var response = await api.Anonymous(handleCookies: false).SendAsync(signOut, Ct);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        await using var connection = await ConnectAsync(api, cookie, elicit: null);

        var result = await connection.Client.CallToolAsync("get_health", cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Contains("session_expired", Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_cookie_takes_effect_on_the_next_call()
    {
        var api = await db.ApiAsync();
        var (_, cookie) = await StaffAdminAsync(api);
        var session = new DelegatedSession { Cookie = "not-a-session" };
        await using var connection = await InProcessServer.ConnectAsync(api.Anonymous(handleCookies: false), session, new McpClientOptions(), Ct);

        Assert.True((await connection.Client.CallToolAsync("get_health", cancellationToken: Ct)).IsError);
        session.Cookie = cookie;

        Assert.NotEqual(true, (await connection.Client.CallToolAsync("get_health", cancellationToken: Ct)).IsError);
    }

    private const string Session = "auction_session";

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static Task<InProcessConnection> ConnectAsync(
        ApiHost api, string cookie, Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicit)
    {
        var options = new McpClientOptions();
        if (elicit is not null)
        {
            options.Handlers = new McpClientHandlers { ElicitationHandler = elicit };
        }

        return InProcessServer.ConnectAsync(api.Anonymous(handleCookies: false), new DelegatedSession { Cookie = cookie }, options, Ct);
    }

    // A staff admin (kind admin, with a password) signed in; their id and the session cookie's value.
    private async Task<(Guid Id, string Cookie)> StaffAdminAsync(ApiHost api)
    {
        var email = await db.InsertPasswordAccountAsync("admin", Password);
        using var response = await api.Anonymous(handleCookies: false).PostAsJsonAsync("/api/v1/account/sign-in", new { email, password = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = (await response.JsonAsync()).GetProperty("id").GetGuid();
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith($"{Session}=", StringComparison.Ordinal)).Split(';')[0];
        return (id, cookie[(Session.Length + 1)..]);
    }
}
