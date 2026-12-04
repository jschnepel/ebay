using System.Text.Json;
using Auction.IntegrationTests.Api;
using Auction.IntegrationTests.Database;
using Auction.Mcp;
using ModelContextProtocol.Protocol;

namespace Auction.IntegrationTests.Mcp;

/// <summary>
/// The MCP write tools (ADR-0006): nothing reaches the API unless the operator confirms, whether the client can't ask,
/// declines or cancels; a confirmed action is the API's own, audited with its reason.
/// </summary>
public sealed class WriteToolsTests(MigratedDatabase db)
{
    public static readonly string[] Writes =
    [
        "suspend_auction", "resume_auction", "cancel_auction", "disable_user", "enable_user", "start_simulation",
        "stop_simulation", "pause_live_simulation", "resume_live_simulation", "reset_demo",
    ];

    private const string Reason = "duplicate listing";
    private const string Title = "Vintage Leica M3";

    [Fact]
    public async Task The_tool_list_is_exactly_the_ADR_list_with_writes_marked_destructive()
    {
        await using var mcp = await McpHarness.StartAsync(db, await db.ApiAsync());

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ReadToolsTests.Reads.Concat(Writes).Order(), tools.Select(t => t.Name).Order());
        Assert.All(tools.Where(t => Writes.Contains(t.Name)), t => Assert.True(t.ProtocolTool.Annotations?.DestructiveHint, t.Name));
        Assert.All(tools.Where(t => Writes.Contains(t.Name)), t => Assert.False(t.ProtocolTool.Annotations?.ReadOnlyHint, t.Name));
        Assert.All(tools.Where(t => !Writes.Contains(t.Name)), t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint, t.Name));
    }

    [Fact]
    public async Task A_client_without_elicitation_support_sends_nothing()
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        await using var mcp = await McpHarness.StartAsync(db, api, elicit: null);

        var (isError, text) = await SuspendAsync(mcp, auctionId);

        Assert.False(isError, text);
        Assert.StartsWith("Not done", text, StringComparison.Ordinal);
        await AssertUntouchedAsync(mcp, auctionId);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task A_confirmation_that_is_not_accepted_sends_nothing(string action)
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        await using var mcp = await McpHarness.StartAsync(db, api, (_, _) => ValueTask.FromResult(new ElicitResult { Action = action }));

        var (isError, text) = await SuspendAsync(mcp, auctionId);

        Assert.False(isError, text);
        Assert.StartsWith("Not done", text, StringComparison.Ordinal);
        await AssertUntouchedAsync(mcp, auctionId);
    }

    [Fact]
    public async Task An_accepted_confirmation_without_the_box_ticked_sends_nothing()
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        await using var mcp = await McpHarness.StartAsync(db, api, (_, _) => ValueTask.FromResult(Accept(confirm: false)));

        var (_, text) = await SuspendAsync(mcp, auctionId);

        Assert.StartsWith("Not done", text, StringComparison.Ordinal);
        await AssertUntouchedAsync(mcp, auctionId);
    }

    [Fact]
    public async Task A_confirmation_handler_that_fails_sends_nothing()
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        await using var mcp = await McpHarness.StartAsync(db, api, (_, _) => throw new InvalidOperationException("The terminal went away."));

        // The SDK resolves the question inside the client's own call, so the client sees its handler's failure.
        var failure = await Record.ExceptionAsync(() => SuspendAsync(mcp, auctionId));

        Assert.IsType<InvalidOperationException>(failure);
        await AssertUntouchedAsync(mcp, auctionId);
    }

    [Fact]
    public async Task An_accepted_confirmation_suspends_the_auction_and_audits_the_reason()
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        var asked = new List<string>();
        await using var mcp = await McpHarness.StartAsync(db, api, (request, _) =>
        {
            asked.Add(request!.Message);
            return ValueTask.FromResult(Accept(confirm: true));
        });

        var (isError, text) = await SuspendAsync(mcp, auctionId);

        Assert.False(isError, text);
        Assert.Equal([$"Suspend auction '{Title}' (active, id {auctionId})? Reason: {Reason}"], asked);
        Assert.Equal("suspended", await StatusAsync(mcp, auctionId), StringComparer.OrdinalIgnoreCase);
        var audit = (await AuditAsync(mcp, auctionId)).Single();
        Assert.Equal(Reason, audit.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Disabling_a_user_names_them_in_the_confirmation()
    {
        var api = await db.ApiAsync();
        var user = await api.SignUpAsync(displayName: "Pat Seller");
        var asked = new List<string>();
        await using var mcp = await McpHarness.StartAsync(db, api, (request, _) =>
        {
            asked.Add(request!.Message);
            return ValueTask.FromResult(new ElicitResult { Action = "decline" });
        });

        var (_, text) = await mcp.CallAsync("disable_user", new Dictionary<string, object?> { ["userId"] = user.Id.ToString(), ["reason"] = Reason });

        Assert.StartsWith("Not done", text, StringComparison.Ordinal);
        Assert.Equal([$"Disable user 'Pat Seller' <{user.Email}> (id {user.Id})? Reason: {Reason}"], asked);
    }

    [Theory]
    [InlineData("suspend_auction", "auctionId")]
    [InlineData("disable_user", "userId")]
    public async Task An_unknown_target_is_not_found_before_asking(string tool, string argument)
    {
        var asks = 0;
        await using var mcp = await McpHarness.StartAsync(db, await db.ApiAsync(), (_, _) =>
        {
            asks++;
            return ValueTask.FromResult(Accept(confirm: true));
        });

        var (isError, text) = await mcp.CallAsync(tool, new Dictionary<string, object?> { [argument] = Guid.NewGuid().ToString(), ["reason"] = Reason });

        Assert.True(isError);
        Assert.Contains($"'{tool}': not_found:", text, StringComparison.Ordinal);
        Assert.Equal(0, asks);
    }

    [Fact]
    public async Task A_reason_over_500_characters_is_refused_before_asking()
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        var asks = 0;
        await using var mcp = await McpHarness.StartAsync(db, api, (_, _) =>
        {
            asks++;
            return ValueTask.FromResult(Accept(confirm: true));
        });

        var (isError, text) = await mcp.CallAsync(
            "suspend_auction", new Dictionary<string, object?> { ["auctionId"] = auctionId.ToString(), ["reason"] = new string('x', 501) });

        Assert.True(isError);
        Assert.Contains("invalid_reason:", text, StringComparison.Ordinal);
        Assert.Equal(0, asks);
        await AssertUntouchedAsync(mcp, auctionId);
    }

    [Fact]
    public async Task An_action_the_api_refuses_is_a_tool_error_carrying_its_status()
    {
        var (api, auctionId) = await ActiveAuctionAsync();
        await using var mcp = await McpHarness.StartAsync(db, api, (_, _) => ValueTask.FromResult(Accept(confirm: true)));

        // Resuming an auction that isn't suspended is a wrong-state refusal.
        var (isError, text) = await mcp.CallAsync(
            "resume_auction", new Dictionary<string, object?> { ["auctionId"] = auctionId.ToString(), ["reason"] = Reason });

        Assert.True(isError);
        Assert.Contains("(HTTP 409)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reset_demo_outside_demo_mode_is_a_not_found_tool_error()
    {
        await using var mcp = await McpHarness.StartAsync(db, await db.ApiAsync(demoMode: false), (_, _) => ValueTask.FromResult(Accept(confirm: true)));

        var (isError, text) = await mcp.CallAsync("reset_demo");

        Assert.True(isError);
        Assert.Contains("'reset_demo': not_found:", text, StringComparison.Ordinal);
    }

    private static ElicitResult Accept(bool confirm) => new()
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(confirm) },
    };

    private async Task<(ApiHost Api, Guid AuctionId)> ActiveAuctionAsync()
    {
        var api = await db.ApiAsync();
        var seller = await api.SignUpAsync();
        return (api, await seller.PublishedAsync(ApiCalls.Terms(title: Title)));
    }

    private static Task<(bool IsError, string Text)> SuspendAsync(McpSession mcp, Guid auctionId) =>
        mcp.CallAsync("suspend_auction", new Dictionary<string, object?> { ["auctionId"] = auctionId.ToString(), ["reason"] = Reason });

    private static async Task<string?> StatusAsync(McpSession mcp, Guid auctionId) =>
        (await mcp.Api.GetAsync($"/api/v1/auctions/{auctionId}", TestContext.Current.CancellationToken)).GetProperty("status").GetString();

    private static async Task<List<JsonElement>> AuditAsync(McpSession mcp, Guid auctionId) =>
        (await mcp.Api.GetAsync($"/api/v1/admin/audit?q={auctionId}", TestContext.Current.CancellationToken))
            .GetProperty("items").EnumerateArray().ToList();

    private static async Task AssertUntouchedAsync(McpSession mcp, Guid auctionId)
    {
        Assert.Equal("active", await StatusAsync(mcp, auctionId), StringComparer.OrdinalIgnoreCase);
        Assert.Empty(await AuditAsync(mcp, auctionId));
    }
}
