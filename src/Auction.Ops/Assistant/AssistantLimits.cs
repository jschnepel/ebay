namespace Auction.Ops.Assistant;

/// <summary>
/// The admin assistant's bounds beyond each question's (ADR-0008): questions answered at once and waiting, conversations
/// kept and how long an idle one lives, events kept per turn, the wait for a confirmation and for a long poll.
/// </summary>
internal sealed record AssistantLimits(
    int Concurrent = 1,
    int Waiting = 4,
    int Conversations = 50,
    TimeSpan? Idle = null,
    int EventsPerTurn = 64,
    TimeSpan? ConfirmWait = null,
    TimeSpan? PollWait = null)
{
    public TimeSpan IdleAfter => Idle ?? TimeSpan.FromMinutes(30);

    public TimeSpan ConfirmFor => ConfirmWait ?? TimeSpan.FromMinutes(2);

    public TimeSpan PollFor => PollWait ?? TimeSpan.FromSeconds(15);
}
