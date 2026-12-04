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
