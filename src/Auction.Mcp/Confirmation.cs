using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Auction.Mcp;

/// <summary>
/// The server's own gate on every write (ADR-0006): the operator is asked through MCP elicitation and must tick
/// "confirm". A client that can't ask, a decline, a cancel or a failed ask all mean nothing is sent.
/// </summary>
internal static partial class Confirmation
{
    public const int MaxReasonLength = 500;
    public const string NotDone =
        "Not done: the operator declined, so nothing changed. If they ask for it again, call this tool again; they will be asked again.";

    private const string Field = "confirm";

    public static string Prompt(string action, string target, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        return string.IsNullOrWhiteSpace(reason) ? $"{action} {target}?" : $"{action} {target}? Reason: {reason}";
    }

    /// <summary>The reason trimmed, or an error the model can act on when it is empty or longer than the API accepts.</summary>
    public static string Reason(string? reason)
    {
        var trimmed = reason?.Trim() ?? "";
        return trimmed.Length is >= 1 and <= MaxReasonLength
            ? trimmed
            : throw new McpException(
                $"invalid_reason: give a reason of 1 to {MaxReasonLength} characters; the seller or user sees it and the audit log keeps it.");
    }

    public static async Task<bool> ConfirmAsync(McpServer server, string prompt, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        if (server.ClientCapabilities?.Elicitation is null)
        {
            LogCannotAsk(logger);
            return false;
        }

        try
        {
            var result = await server.ElicitAsync(Request(prompt), cancellationToken);
            return result.IsAccepted
                && result.Content is { } content
                && content.TryGetValue(Field, out var confirm)
                && confirm.ValueKind == JsonValueKind.True;
        }
        catch (McpException e)
        {
            LogAskFailed(logger, e);
            return false;
        }
    }

    private static ElicitRequestParams Request(string prompt) => new()
    {
        Message = prompt,
        RequestedSchema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                [Field] = new ElicitRequestParams.BooleanSchema { Title = "Confirm", Description = "Tick to carry out this action.", Default = false },
            },
            Required = [Field],
        },
    };

    [LoggerMessage(1, LogLevel.Warning, "A write was refused because the client can't ask the operator to confirm")]
    private static partial void LogCannotAsk(ILogger logger);

    [LoggerMessage(2, LogLevel.Warning, "Asking the operator to confirm failed; nothing was sent")]
    private static partial void LogAskFailed(ILogger logger, Exception exception);
}
