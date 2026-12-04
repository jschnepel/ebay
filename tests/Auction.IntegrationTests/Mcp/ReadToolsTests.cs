using System.Text.Json;
using Auction.IntegrationTests.Api;
using Auction.IntegrationTests.Database;
using Auction.Mcp;

namespace Auction.IntegrationTests.Mcp;

/// <summary>The MCP read tools against the real API (ADR-0006): admin reads as compact, paged JSON; bad input as readable errors.</summary>
public sealed class ReadToolsTests(MigratedDatabase db)
{
    public static readonly string[] Reads =
    [
        "get_health", "get_kpis", "get_activity", "search_auctions", "get_auction", "search_users", "get_user",
        "get_audit_log", "search_events", "get_event_histogram", "get_simulator", "get_demo_state",
    ];

    [Fact]
    public async Task Every_ADR_read_is_a_read_only_tool()
    {
        await using var mcp = await McpHarness.StartAsync(db, await db.ApiAsync());

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Subset(tools.Select(t => t.Name).ToHashSet(), Reads.ToHashSet());
        Assert.All(tools.Where(t => Reads.Contains(t.Name)), t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint, t.Name));
    }

    [Fact]
    public async Task Get_health_names_each_component()
    {
        await using var mcp = await McpHarness.StartAsync(db, await db.ApiAsync());

        var (isError, text) = await mcp.CallAsync("get_health");

        Assert.False(isError, text);
        Assert.Contains("\"API\"", text, StringComparison.Ordinal);
        Assert.Contains("\"Engine\"", text, StringComparison.Ordinal);
        Assert.Contains("\"PostgreSQL\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_auctions_returns_at_most_20_and_a_cursor_that_reaches_the_rest()
    {
        // The test host caps pages at 5; this test needs the production cap above the tools' 20.
        await using var api = await db.ApiWithAsync(new Dictionary<string, string> { ["Api:MaxPageSize"] = "50" });
        var title = $"Paged {Guid.NewGuid():N}";
        // Two sellers, since one may publish only 20 auctions a day.
        foreach (var count in new[] { 11, 10 })
        {
            var seller = await api.SignUpAsync();
            for (var i = 0; i < count; i++)
            {
                _ = await seller.PublishedAsync(ApiCalls.Terms(title: title));
            }
        }

        await using var mcp = await McpHarness.StartAsync(db, api);

        var first = Json((await mcp.CallAsync("search_auctions", new Dictionary<string, object?> { ["query"] = title })).Text);
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = Json((await mcp.CallAsync("search_auctions", new Dictionary<string, object?> { ["query"] = title, ["cursor"] = cursor })).Text);

        var firstIds = Ids(first);
        Assert.Equal(20, firstIds.Count);
        Assert.NotNull(cursor);
        Assert.Single(Ids(second));
        Assert.Empty(Ids(second).Intersect(firstIds));
    }

    [Fact]
    public async Task Get_auction_includes_bids_and_dollar_prices()
    {
        var api = await db.ApiAsync();
        var seller = await api.SignUpAsync();
        var bidder = await api.SignUpAsync();
        var auctionId = await seller.PublishedAsync();
        var minimum = (await bidder.Http.GetJsonAsync($"/api/v1/auctions/{auctionId}")).GetProperty("minimumNextBidCents").GetInt64();
        using (var bid = await bidder.Http.BidAsync(auctionId, minimum))
        {
            Assert.True(bid.IsSuccessStatusCode);
        }

        await using var mcp = await McpHarness.StartAsync(db, api);

        var (isError, text) = await mcp.CallAsync("get_auction", new Dictionary<string, object?> { ["auctionId"] = auctionId.ToString() });

        Assert.False(isError, text);
        var result = Json(text);
        Assert.Single(result.GetProperty("bids").GetProperty("items").EnumerateArray());
        Assert.StartsWith("$", result.GetProperty("auction").GetProperty("openingPrice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_auction_is_a_tool_error_with_not_found()
    {
        await using var mcp = await McpHarness.StartAsync(db, await db.ApiAsync());

        var (isError, text) = await mcp.CallAsync("get_auction", new Dictionary<string, object?> { ["auctionId"] = Guid.CreateVersion7().ToString() });

        Assert.True(isError);
        Assert.Contains("'get_auction': not_found:", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("get_auction", "auctionId")]
    [InlineData("get_user", "userId")]
    public async Task Malformed_ids_are_a_tool_error_without_calling_the_api(string tool, string argument)
    {
        // An API nobody listens on: a call that reached it would fail as api_unreachable instead.
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9") };
        var nowhere = new AdminApi(http, new McpSettings(new Uri("http://127.0.0.1:9"), "nobody@auction.test", "x"), new AdminApiLimits(), TimeProvider.System);
        await using var mcp = await McpHarness.StartAsync(nowhere);

        var (isError, text) = await mcp.CallAsync(tool, new Dictionary<string, object?> { [argument] = "abc" });

        Assert.True(isError);
        Assert.Contains($"'{tool}': invalid_id:", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("search_auctions", "status", "pending")]
    [InlineData("search_users", "kind", "visitor")]
    [InlineData("search_users", "state", "active")]
    public async Task An_unknown_filter_value_is_a_tool_error_without_calling_the_api(string tool, string argument, string value)
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9") };
        var nowhere = new AdminApi(http, new McpSettings(new Uri("http://127.0.0.1:9"), "nobody@auction.test", "x"), new AdminApiLimits(), TimeProvider.System);
        await using var mcp = await McpHarness.StartAsync(nowhere);

        var (isError, text) = await mcp.CallAsync(tool, new Dictionary<string, object?> { [argument] = value });

        Assert.True(isError);
        Assert.Contains($"'{tool}': invalid_{argument}:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_capitalised_status_still_filters()
    {
        var api = await db.ApiAsync();
        var title = $"Status {Guid.NewGuid():N}";
        var auctionId = await (await api.SignUpAsync()).PublishedAsync(ApiCalls.Terms(title: title));
        await using var mcp = await McpHarness.StartAsync(db, api);

        var (isError, text) = await mcp.CallAsync("search_auctions", new Dictionary<string, object?> { ["query"] = title, ["status"] = "Active" });

        Assert.False(isError, text);
        Assert.Equal([auctionId.ToString()], Ids(Json(text)));
    }

    [Theory]
    [InlineData("get_audit_log")]
    [InlineData("search_events")]
    public async Task Audit_and_event_reads_take_the_cursor_they_return(string tool)
    {
        await using var api = await db.ApiWithAsync(new Dictionary<string, string> { ["Api:MaxPageSize"] = "50" });
        var title = $"Audited {Guid.NewGuid():N}";
        var auctionId = await (await api.SignUpAsync()).PublishedAsync(ApiCalls.Terms(title: title));
        await using var mcp = await McpHarness.StartAsync(db, api);
        for (var i = 0; i < 21; i++)
        {
            var verb = i % 2 == 0 ? "suspend" : "resume";
            _ = await mcp.Api.SendAsync(HttpMethod.Post, $"/api/v1/admin/auctions/{auctionId}/{verb}", new { reason = "paging" }, TestContext.Current.CancellationToken);
        }

        var query = tool == "get_audit_log" ? auctionId.ToString() : title;
        // Publishing is a listing event with the same title; only the 21 admin actions are paged here.
        var filter = new Dictionary<string, object?> { ["query"] = query };
        if (tool == "search_events")
        {
            filter["category"] = "admin";
        }

        // Twenty events may pass the 8,000-character cut, so the first page is read as text: its cursor comes first.
        var (_, first) = await mcp.CallAsync(tool, filter);
        var cursor = System.Text.RegularExpressions.Regex.Match(first, @"^\{""nextCursor"":""([^""]+)""").Groups[1].Value;
        var (isError, text) = await mcp.CallAsync(tool, new Dictionary<string, object?>(filter) { ["cursor"] = cursor });

        Assert.NotEmpty(cursor);
        Assert.False(isError, text);
        var second = Json(text).GetProperty("items").EnumerateArray().Select(item => item.GetRawText()).ToList();
        Assert.Single(second);
        Assert.DoesNotContain(second.Single(), first, StringComparison.Ordinal);
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static List<string?> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToList();
}
