namespace Auction.Mcp;

/// <summary>
/// A refusal or failure from the admin API: its HTTP status (0 when it didn't answer), the stable <c>code</c> from
/// its Problem Details, and the human-readable detail.
/// </summary>
public sealed class AdminApiException(int status, string code, string detail) : Exception($"{code}: {detail} (HTTP {status})")
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public string Detail { get; } = detail;
}
