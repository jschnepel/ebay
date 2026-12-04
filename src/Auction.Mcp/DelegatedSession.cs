namespace Auction.Mcp;

/// <summary>
/// The signed-in admin's session the server acts with in the Admin area's assistant (ADR-0008), instead of signing in
/// as the operator. The assistant sets it before each question, so a new sign-in takes effect on the next call. Held
/// in memory only and never logged.
/// </summary>
public sealed class DelegatedSession
{
    /// <summary>The value of the API's session cookie; null or empty means no session.</summary>
    public string? Cookie { get; set; }
}
