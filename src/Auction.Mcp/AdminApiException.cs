using ModelContextProtocol;

namespace Auction.Mcp;

/// <summary>
/// A refusal or failure from the admin API: its HTTP status (0 when it didn't answer), the stable <c>code</c> from
/// its Problem Details, and the human-readable detail. As an <see cref="McpException"/>, a tool that lets it escape
/// returns its message to the model as an error result.
/// </summary>
public sealed class AdminApiException(int status, string code, string detail) : McpException(Describe(status, code, detail))
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public string Detail { get; } = detail;

    private static string Describe(int status, string code, string detail) =>
        status == 0 ? $"{code}: {detail}" : $"{code}: {detail} (HTTP {status})";
}
