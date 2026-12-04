namespace Auction.Ops;

/// <summary>The console's bounds (ADR-0006): tool calls per question, history kept, question length and the model's answer wait.</summary>
internal sealed record ChatLimits(int MaxToolCalls = 8, int MaxHistory = 20, int MaxQuestionLength = 2_000, TimeSpan? AnswerWait = null)
{
    public static readonly TimeSpan DefaultAnswerWait = TimeSpan.FromSeconds(120);

    public TimeSpan Wait => AnswerWait ?? DefaultAnswerWait;
}
