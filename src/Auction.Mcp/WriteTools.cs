using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Auction.Mcp;

/// <summary>
/// The write tools (ADR-0006). Each checks its arguments, asks the operator to confirm (<see cref="Confirmation"/>),
/// and only then calls the admin API, which audits the action and enforces every rule about it.
/// </summary>
[McpServerToolType]
internal sealed class WriteTools(AdminApi api, ILogger<WriteTools> logger)
{
    private const string Admin = "/api/v1/admin";

    [McpServerTool(Name = "suspend_auction", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Suspend an active auction: bids are refused until it is resumed. Asks the operator to confirm. The reason is shown to the seller and bidders.")]
    public Task<string> SuspendAuctionAsync(McpServer server, [Description("The auction's id")] string auctionId, [Description("Why, 1-500 characters")] string reason, CancellationToken cancellationToken) =>
        AuctionAsync(server, "suspend", "Suspend auction", auctionId, reason, cancellationToken);

    [McpServerTool(Name = "resume_auction", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Resume a suspended auction so it takes bids again. Asks the operator to confirm.")]
    public Task<string> ResumeAuctionAsync(McpServer server, [Description("The auction's id")] string auctionId, [Description("Why, 1-500 characters")] string reason, CancellationToken cancellationToken) =>
        AuctionAsync(server, "resume", "Resume auction", auctionId, reason, cancellationToken);

    [McpServerTool(Name = "cancel_auction", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Cancel a scheduled, active or suspended auction for good; its history is kept. Asks the operator to confirm.")]
    public Task<string> CancelAuctionAsync(McpServer server, [Description("The auction's id")] string auctionId, [Description("Why, 1-500 characters")] string reason, CancellationToken cancellationToken) =>
        AuctionAsync(server, "cancel", "Cancel auction", auctionId, reason, cancellationToken);

    [McpServerTool(Name = "disable_user", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Disable a user account: its sessions end and it can't sign in until enabled. Asks the operator to confirm.")]
    public Task<string> DisableUserAsync(McpServer server, [Description("The user's id")] string userId, [Description("Why, 1-500 characters")] string reason, CancellationToken cancellationToken) =>
        UserAsync(server, "disable", "Disable user", userId, reason, cancellationToken);

    [McpServerTool(Name = "enable_user", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Enable a disabled user account. Asks the operator to confirm.")]
    public Task<string> EnableUserAsync(McpServer server, [Description("The user's id")] string userId, [Description("Why, 1-500 characters")] string reason, CancellationToken cancellationToken) =>
        UserAsync(server, "enable", "Enable user", userId, reason, cancellationToken);

    [McpServerTool(Name = "start_simulation", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Start one bounded load-simulator run with a profile from get_simulator. Asks the operator to confirm.")]
    public Task<string> StartSimulationAsync(McpServer server, [Description("A profile name from get_simulator")] string profile, CancellationToken cancellationToken)
    {
        var name = string.IsNullOrWhiteSpace(profile) ? throw new McpException("invalid_profile: name a profile from get_simulator.") : profile.Trim();
        return ActAsync(server, Confirmation.Prompt("Start a simulator run with profile", name, null), HttpMethod.Post, $"{Admin}/simulator/runs", new { profile = name }, cancellationToken);
    }

    [McpServerTool(Name = "stop_simulation", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Stop the current load-simulator run. Asks the operator to confirm.")]
    public Task<string> StopSimulationAsync(McpServer server, CancellationToken cancellationToken) =>
        ActAsync(server, Confirmation.Prompt("Stop", "the current simulator run", null), HttpMethod.Delete, $"{Admin}/simulator/runs/current", null, cancellationToken);

    [McpServerTool(Name = "pause_live_simulation", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Pause the always-on live simulation of sellers and bidders. Asks the operator to confirm.")]
    public Task<string> PauseLiveSimulationAsync(McpServer server, CancellationToken cancellationToken) =>
        ActAsync(server, Confirmation.Prompt("Pause", "the live simulation", null), HttpMethod.Delete, $"{Admin}/simulator/live", null, cancellationToken);

    [McpServerTool(Name = "resume_live_simulation", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Resume the live simulation of sellers and bidders. Asks the operator to confirm.")]
    public Task<string> ResumeLiveSimulationAsync(McpServer server, CancellationToken cancellationToken) =>
        ActAsync(server, Confirmation.Prompt("Resume", "the live simulation", null), HttpMethod.Post, $"{Admin}/simulator/live", null, cancellationToken);

    [McpServerTool(Name = "reset_demo", Destructive = true, ReadOnly = false, Idempotent = false, OpenWorld = false)]
    [Description("Reset the demo now: visitor accounts and their auctions are removed and the seed is restored. Asks the operator to confirm.")]
    public Task<string> ResetDemoAsync(McpServer server, CancellationToken cancellationToken) =>
        ActAsync(server, Confirmation.Prompt("Reset", "the demo", null), HttpMethod.Post, $"{Admin}/demo/reset", null, cancellationToken);

    // The operator approves what they can recognise, so the prompt names the auction or user, read just before asking;
    // an unknown id is the API's not_found and nobody is asked.
    private async Task<string> AuctionAsync(McpServer server, string verb, string action, string auctionId, string reason, CancellationToken cancellationToken)
    {
        var id = ToolArguments.Id(auctionId, "auctionId");
        var why = Confirmation.Reason(reason);
        var auction = await api.GetAsync($"/api/v1/auctions/{id}", cancellationToken);
        var target = $"'{Text(auction, "title")}' ({Text(auction, "status")}, id {id})";
        return await ActAsync(server, Confirmation.Prompt(action, target, why), HttpMethod.Post, $"{Admin}/auctions/{id}/{verb}", new { reason = why }, cancellationToken);
    }

    private async Task<string> UserAsync(McpServer server, string verb, string action, string userId, string reason, CancellationToken cancellationToken)
    {
        var id = ToolArguments.Id(userId, "userId");
        var why = Confirmation.Reason(reason);
        var user = await api.GetAsync($"{Admin}/users/{id}", cancellationToken);
        var target = $"'{Text(user, "displayName")}' <{Text(user, "email")}> (id {id})";
        return await ActAsync(server, Confirmation.Prompt(action, target, why), HttpMethod.Post, $"{Admin}/users/{id}/{verb}", new { reason = why }, cancellationToken);
    }

    private static string Text(JsonElement json, string property) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "?"
            : "?";

    private async Task<string> ActAsync(McpServer server, string prompt, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        if (!await Confirmation.ConfirmAsync(server, prompt, logger, cancellationToken))
        {
            return Confirmation.NotDone;
        }

        var result = await api.SendAsync(method, path, body, cancellationToken);
        return result is { } json ? ToolText.Render(json) : "Done.";
    }
}
