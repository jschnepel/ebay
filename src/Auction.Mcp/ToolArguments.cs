using ModelContextProtocol;

namespace Auction.Mcp;

/// <summary>Checks a model's arguments before any HTTP call, so an invented id is an error it can read and correct.</summary>
internal static class ToolArguments
{
    /// <summary>Items per list call (ADR-0006).</summary>
    public const int PageSize = 20;

    public static Guid Id(string? value, string what)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(what);
        return Guid.TryParse(value, out var id) && id != Guid.Empty
            ? id
            : throw new McpException($"invalid_id: {what} must be a GUID such as 0193b0d4-6f1e-7a2c-9a51-3c2d8e4f5a6b; look it up with a search tool first.");
    }

    public static readonly string[] AuctionStatuses = ["scheduled", "active", "suspended", "closed", "cancelled"];
    public static readonly string[] UserKinds = ["self_registered", "visitor_admin", "seeded", "simulator", "admin"];
    public static readonly string[] UserStates = ["enabled", "disabled"];

    /// <summary>
    /// The value in lower case when it is one of <paramref name="allowed"/>, null when blank, or an error naming the
    /// choices: the API matches these exactly, and an unknown value would read as "none found".
    /// </summary>
    public static string? OneOf(string? value, string what, string[] allowed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(what);
        ArgumentNullException.ThrowIfNull(allowed);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var lower = value.Trim().ToLowerInvariant();
        return allowed.Contains(lower, StringComparer.Ordinal)
            ? lower
            : throw new McpException($"invalid_{what}: {what} must be one of {string.Join(", ", allowed)}.");
    }

    /// <summary>A path with the non-empty query values escaped and appended.</summary>
    public static string Query(string path, params ReadOnlySpan<(string Name, string? Value)> parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var query = new List<string>(parts.Length);
        foreach (var (name, value) in parts)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                query.Add($"{name}={Uri.EscapeDataString(value.Trim())}");
            }
        }

        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }
}
