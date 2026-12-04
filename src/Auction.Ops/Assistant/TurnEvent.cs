namespace Auction.Ops.Assistant;

/// <summary>
/// One thing that happened in a turn, numbered from 1: <c>queued</c>, <c>started</c>, <c>tool</c> (a call about to
/// run), <c>confirm</c> (an action waiting for the admin, with its id), <c>decided</c> (that action confirmed or
/// declined), and last <c>answer</c> or <c>error</c>.
/// </summary>
public sealed record TurnEvent(int Seq, string Kind, string Text, Guid? ConfirmId);

/// <summary>A turn's events after the sequence number asked for, and whether the turn has ended.</summary>
public sealed record TurnPage(IReadOnlyList<TurnEvent> Events, bool Done);

/// <summary>What asking a question led to.</summary>
internal abstract record StartResult
{
    private StartResult()
    {
    }

    /// <summary>The question is queued as this turn.</summary>
    public sealed record Started(Guid TurnId) : StartResult;

    /// <summary>The model is answering as many questions as may wait; nothing was queued.</summary>
    public sealed record Busy : StartResult;

    /// <summary>This admin's previous question hasn't been answered yet.</summary>
    public sealed record InProgress : StartResult;
}
