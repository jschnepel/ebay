namespace Auction.Ops.Assistant;

/// <summary>
/// One question and what happened while it was answered, read by long polling. At most one confirmation is open at a
/// time; events past the limit are dropped, except the answer or error that ends the turn.
/// </summary>
internal sealed class Turn(int capacity)
{
    private readonly Lock gate = new();
    private readonly List<TurnEvent> events = [];
    private TaskCompletionSource changed = NewSignal();
    private (Guid Id, TaskCompletionSource<bool> Answer)? pending;
    private bool done;

    public Guid Id { get; } = Guid.NewGuid();

    public bool Done
    {
        get
        {
            lock (gate)
            {
                return done;
            }
        }
    }

    /// <summary>Records an event while the turn runs; dropped once only the closing event's place is left.</summary>
    public void Add(string kind, string text, Guid? confirmId = null)
    {
        lock (gate)
        {
            if (done || events.Count >= capacity - 1)
            {
                return;
            }

            Append(kind, text, confirmId);
        }
    }

    /// <summary>Ends the turn with its answer or error; only the first ending counts.</summary>
    public void End(string kind, string text)
    {
        lock (gate)
        {
            if (done)
            {
                return;
            }

            done = true;
            pending?.Answer.TrySetResult(false);
            pending = null;
            Append(kind, text, null);
        }
    }

    /// <summary>Opens a confirmation, shown to the admin as a <c>confirm</c> event; the task is their answer.</summary>
    public (Guid Id, Task<bool> Answer) Ask(string prompt)
    {
        lock (gate)
        {
            pending?.Answer.TrySetResult(false);
            var id = Guid.NewGuid();
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = (id, answer);
            Append("confirm", prompt, id);
            return (id, answer.Task);
        }
    }

    /// <summary>Answers the open confirmation with this id; false when there is none.</summary>
    public bool Answer(Guid confirmId, bool accept)
    {
        lock (gate)
        {
            if (pending is not { } open || open.Id != confirmId)
            {
                return false;
            }

            pending = null;
            return open.Answer.TrySetResult(accept);
        }
    }

    /// <summary>Closes the confirmation with this id unanswered, so a late answer is refused.</summary>
    public void Expire(Guid confirmId)
    {
        lock (gate)
        {
            if (pending is { } open && open.Id == confirmId)
            {
                pending = null;
                open.Answer.TrySetResult(false);
            }
        }
    }

    /// <summary>The events after <paramref name="after"/>, waiting up to <paramref name="wait"/> for one when there are none yet.</summary>
    public async Task<TurnPage> ReadAsync(int after, TimeSpan wait, TimeProvider time, CancellationToken cancellationToken)
    {
        Task signal;
        lock (gate)
        {
            if (done || events.Count > Math.Max(after, 0))
            {
                return Page(after);
            }

            signal = changed.Task;
        }

        try
        {
            await signal.WaitAsync(wait, time, cancellationToken);
        }
        catch (TimeoutException)
        {
            // Nothing new within the wait: an empty page, and the reader asks again.
        }

        lock (gate)
        {
            return Page(after);
        }
    }

    private TurnPage Page(int after) => new([.. events.Skip(Math.Max(after, 0))], done);

    private void Append(string kind, string text, Guid? confirmId)
    {
        events.Add(new TurnEvent(events.Count + 1, kind, text, confirmId));
        var signal = changed;
        changed = NewSignal();
        signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
