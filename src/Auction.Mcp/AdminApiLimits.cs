using System.Net.Http.Headers;

namespace Auction.Mcp;

/// <summary>The admin API client's bounds (ADR-0006): retries of a 503 and the longest wait between them.</summary>
internal sealed record AdminApiLimits(int MaxServiceRetries = 3, TimeSpan? MaxRetryWait = null)
{
    public static readonly TimeSpan DefaultRetryCap = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan DefaultRetryWait = TimeSpan.FromSeconds(1);

    public TimeSpan RetryCap => MaxRetryWait ?? DefaultRetryCap;

    /// <summary>The server's Retry-After (a delay or a date), or a second when it sent none, never longer than <paramref name="cap"/>.</summary>
    public static TimeSpan RetryWait(RetryConditionHeaderValue? retryAfter, DateTimeOffset now, TimeSpan cap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cap, TimeSpan.Zero);

        var asked = retryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => DefaultRetryWait,
        };
        return asked < TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(asked.Ticks, cap.Ticks));
    }
}
