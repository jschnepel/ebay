using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using ModelContextProtocol.Server;

namespace Auction.Mcp;

/// <summary>
/// The read tools (ADR-0006): each is one or a few admin API reads, rendered as compact JSON. Lists return at most
/// 20 items and a <c>nextCursor</c> to pass back for more.
/// </summary>
[McpServerToolType]
internal sealed class ReadTools(AdminApi api)
{
    private const string Admin = "/api/v1/admin";
    private const string Categories = "account, admin, listing or bid; several comma-separated";
    private static readonly string Size = ToolArguments.PageSize.ToString(CultureInfo.InvariantCulture);

    [McpServerTool(Name = "get_health", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Health of each component (API, engine, PostgreSQL, Redis) and the outbox backlog. Start here when asked whether the system is working.")]
    public async Task<string> GetHealthAsync(CancellationToken cancellationToken) =>
        ToolText.Render(await api.GetAsync($"{Admin}/health", cancellationToken));

    [McpServerTool(Name = "get_kpis", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Latency over the last window: count, p50 and p95 in milliseconds for API requests, bids, engine calls and live-update lag.")]
    public async Task<string> GetKpisAsync(CancellationToken cancellationToken) =>
        ToolText.Render(await api.GetAsync($"{Admin}/kpis", cancellationToken));

    [McpServerTool(Name = "get_activity", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("What is happening now: active auctions, bids in the last five minutes, the most recent bids and users online.")]
    public async Task<string> GetActivityAsync(CancellationToken cancellationToken) =>
        ToolText.Render(await api.GetAsync($"{Admin}/activity", cancellationToken));

    [McpServerTool(Name = "search_auctions", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Find auctions by title, seller name, seller id or auction id, optionally by status (scheduled, active, suspended, closed, cancelled). Returns up to 20 and a nextCursor.")]
    public async Task<string> SearchAuctionsAsync(
        [Description("Text to match, or an id")] string? query = null,
        [Description("scheduled, active, suspended, closed or cancelled")] string? status = null,
        [Description("nextCursor from the previous page")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ToolText.Render(await api.GetAsync(
            ToolArguments.Query(
                $"{Admin}/auctions", ("pageSize", Size), ("q", query), ("status", ToolArguments.OneOf(status, "status", ToolArguments.AuctionStatuses)),
                ("cursor", cursor)),
            cancellationToken));

    [McpServerTool(Name = "get_auction", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("One auction's details with its 20 most recent bids. Needs the auction's id from search_auctions.")]
    public async Task<string> GetAuctionAsync([Description("The auction's id (a GUID)")] string auctionId, CancellationToken cancellationToken)
    {
        var id = ToolArguments.Id(auctionId, "auctionId");
        var auction = await api.GetAsync($"/api/v1/auctions/{id}", cancellationToken);
        var bids = await api.GetAsync($"/api/v1/auctions/{id}/bids?pageSize={Size}", cancellationToken);
        return ToolText.Render(new { auction, bids });
    }

    [McpServerTool(Name = "search_users", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Find user accounts by name, email or id, optionally by kind (self_registered, visitor_admin, seeded, simulator, admin) or state (enabled, disabled). Returns up to 20 and a nextCursor.")]
    public async Task<string> SearchUsersAsync(
        [Description("Text to match, or an id")] string? query = null,
        [Description("self_registered, visitor_admin, seeded, simulator or admin")] string? kind = null,
        [Description("enabled or disabled")] string? state = null,
        [Description("nextCursor from the previous page")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ToolText.Render(await api.GetAsync(
            ToolArguments.Query(
                $"{Admin}/users", ("pageSize", Size), ("q", query), ("kind", ToolArguments.OneOf(kind, "kind", ToolArguments.UserKinds)),
                ("state", ToolArguments.OneOf(state, "state", ToolArguments.UserStates)), ("cursor", cursor)),
            cancellationToken));

    [McpServerTool(Name = "get_user", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("One user's profile with their 20 most recent listings and bidding. Needs the user's id from search_users.")]
    public async Task<string> GetUserAsync([Description("The user's id (a GUID)")] string userId, CancellationToken cancellationToken)
    {
        var id = ToolArguments.Id(userId, "userId");
        var profile = await api.GetAsync($"{Admin}/users/{id}", cancellationToken);
        var listings = await api.GetAsync($"{Admin}/users/{id}/listings?pageSize={Size}", cancellationToken);
        var bidding = await api.GetAsync($"{Admin}/users/{id}/bidding?pageSize={Size}", cancellationToken);
        return ToolText.Render(new { profile, listings, bidding });
    }

    [McpServerTool(Name = "get_audit_log", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("The 20 most recent admin actions (who, what, target, reason), optionally only those matching an admin, target id or text. Returns a nextCursor for older ones.")]
    public async Task<string> GetAuditLogAsync(
        [Description("Text, admin id or target id to match")] string? query = null,
        [Description("nextCursor from the previous page")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ToolText.Render(await api.GetAsync(ToolArguments.Query($"{Admin}/audit", ("pageSize", Size), ("q", query), ("cursor", cursor)), cancellationToken));

    [McpServerTool(Name = "search_events", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("The 20 most recent log events in a time window (UTC, ISO 8601; the last hour by default), optionally by category, text or user id. Returns a nextCursor for older ones.")]
    // Each parameter is a tool argument the model fills in by name; the SDK builds the tool's schema from them.
    [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Tool arguments")]
    public async Task<string> SearchEventsAsync(
        [Description("Window start, UTC ISO 8601")] string? fromUtc = null,
        [Description("Window end, UTC ISO 8601")] string? toUtc = null,
        [Description(Categories)] string? category = null,
        [Description("Text to match")] string? query = null,
        [Description("A user's id (a GUID)")] string? userId = null,
        [Description("nextCursor from the previous page")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ToolText.Render(await api.GetAsync(
            EventPath("/events", new EventFilter(fromUtc, toUtc, category, query, userId, cursor), withPageSize: true), cancellationToken));

    [McpServerTool(Name = "get_event_histogram", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Event counts over time for the same filters as search_events: use it to spot spikes before reading events.")]
    public async Task<string> GetEventHistogramAsync(
        [Description("Window start, UTC ISO 8601")] string? fromUtc = null,
        [Description("Window end, UTC ISO 8601")] string? toUtc = null,
        [Description(Categories)] string? category = null,
        [Description("Text to match")] string? query = null,
        [Description("A user's id (a GUID)")] string? userId = null,
        CancellationToken cancellationToken = default) =>
        ToolText.Render(await api.GetAsync(EventPath("/events/histogram", new EventFilter(fromUtc, toUtc, category, query, userId, Cursor: null), withPageSize: false), cancellationToken));

    [McpServerTool(Name = "get_simulator", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("The load simulator: whether it is available, its profiles, the current run and whether live simulation is paused.")]
    public async Task<string> GetSimulatorAsync(CancellationToken cancellationToken) =>
        ToolText.Render(await api.GetAsync($"{Admin}/simulator", cancellationToken));

    [McpServerTool(Name = "get_demo_state", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("The demo's daily reset: whether one is pending, when the last ran and when the next is scheduled.")]
    public async Task<string> GetDemoStateAsync(CancellationToken cancellationToken) =>
        ToolText.Render(await api.GetAsync($"{Admin}/demo", cancellationToken));

    private static string EventPath(string route, EventFilter filter, bool withPageSize)
    {
        var user = string.IsNullOrWhiteSpace(filter.UserId) ? null : ToolArguments.Id(filter.UserId, "userId").ToString();
        return ToolArguments.Query(
            Admin + route, ("pageSize", withPageSize ? Size : null), ("from", filter.FromUtc), ("to", filter.ToUtc),
            ("category", filter.Category), ("q", filter.Query), ("user", user), ("cursor", filter.Cursor));
    }

    private sealed record EventFilter(string? FromUtc, string? ToUtc, string? Category, string? Query, string? UserId, string? Cursor);
}
