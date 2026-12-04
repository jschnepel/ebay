namespace Auction.Ops;

/// <summary>
/// The answer wait for the current question (ADR-0006), held while the operator is asked to confirm, so their time to
/// decide never counts against the model. One question runs at a time; the lock covers a hold racing the timer.
/// </summary>
internal sealed class AnswerClock(TimeProvider time)
{
    private readonly Lock gate = new();
    private CancellationTokenSource? current;
    private TimeSpan left;
    private long since;

    /// <summary>Starts the wait for a question; the caller disposes the source when the question ends.</summary>
    public CancellationTokenSource Start(TimeSpan wait, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (gate)
        {
            current = source;
            left = wait;
            since = time.GetTimestamp();
            source.CancelAfter(wait);
        }

        return source;
    }

    /// <summary>Stops the wait, keeping what is left of it.</summary>
    public void Hold()
    {
        lock (gate)
        {
            if (current is not { IsCancellationRequested: false } source)
            {
                return;
            }

            left -= time.GetElapsedTime(since);
            source.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Starts the wait again with what was left when it was held.</summary>
    public void Release()
    {
        lock (gate)
        {
            if (current is not { IsCancellationRequested: false } source)
            {
                return;
            }

            since = time.GetTimestamp();
            source.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }
    }

    /// <summary>Forgets the question's wait, before its source is disposed.</summary>
    public void Stop()
    {
        lock (gate)
        {
            current = null;
        }
    }
}
