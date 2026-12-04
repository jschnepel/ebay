using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace Auction.Ops.Assistant;

/// <summary>
/// The admin assistant's conversations (ADR-0008), one per admin, each question a <see cref="Turn"/> answered in the
/// background and read by long polling. The model answers <see cref="AssistantLimits.Concurrent"/> questions at once
/// with <see cref="AssistantLimits.Waiting"/> more queued; an admin has one question in progress at a time. A write's
/// confirmation waits for the asking admin, holding the answer clock, and is declined when nobody answers in time.
/// </summary>
internal sealed partial class Conversations : IAsyncDisposable
{
    private readonly IChatClient model;
    private readonly ToolSetFactory toolSets;
    private readonly AssistantLimits limits;
    private readonly ChatLimits chat;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Conversation> byUser = [];
    private readonly HashSet<Task> running = [];
    private readonly SemaphoreSlim answering;
    private readonly CancellationTokenSource stopping = new();
    private int admitted;

    public Conversations(
        IChatClient model, ToolSetFactory toolSets, AssistantLimits limits, ChatLimits chat, TimeProvider time, ILogger? logger = null)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.toolSets = toolSets ?? throw new ArgumentNullException(nameof(toolSets));
        this.limits = limits ?? throw new ArgumentNullException(nameof(limits));
        this.chat = chat ?? throw new ArgumentNullException(nameof(chat));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.logger = logger ?? NullLogger.Instance;
        answering = new SemaphoreSlim(limits.Concurrent, limits.Concurrent);
    }

    /// <summary>Queues <paramref name="question"/> for the admin, acting with <paramref name="sessionCookie"/> from now on.</summary>
    public StartResult Start(Guid userId, string sessionCookie, string question)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionCookie);
        ArgumentNullException.ThrowIfNull(question);

        Conversation conversation;
        Turn turn;
        lock (gate)
        {
            var now = time.GetTimestamp();
            EndIdle(now);
            byUser.TryGetValue(userId, out var existing);
            if (existing is { Running: true })
            {
                return new StartResult.InProgress();
            }

            if (admitted >= limits.Concurrent + limits.Waiting)
            {
                return new StartResult.Busy();
            }

            if (existing is null)
            {
                if (byUser.Count >= limits.Conversations && !EndLeastRecentlyUsed())
                {
                    return new StartResult.Busy();
                }

                existing = new Conversation(userId, time);
                byUser[userId] = existing;
            }

            conversation = existing;
            conversation.Session.Cookie = sessionCookie;
            conversation.LastUsed = now;
            conversation.Running = true;
            admitted++;
            turn = new Turn(limits.EventsPerTurn);
            turn.Add("queued", "Waiting for the model.");
            conversation.Current = turn;
        }

        var task = Task.Run(() => AnswerAsync(conversation, turn, question), CancellationToken.None);
        lock (gate)
        {
            if (!task.IsCompleted)
            {
                running.Add(task);
            }
        }

        _ = task.ContinueWith(
            done =>
            {
                lock (gate)
                {
                    running.Remove(done);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new StartResult.Started(turn.Id);
    }

    /// <summary>The admin's turn's events after <paramref name="after"/>; null when that turn isn't theirs or is gone.</summary>
    public async Task<TurnPage?> ReadAsync(Guid userId, Guid turnId, int after, CancellationToken cancellationToken)
    {
        Turn turn;
        lock (gate)
        {
            if (!byUser.TryGetValue(userId, out var conversation) || conversation.Current is not { } current || current.Id != turnId)
            {
                return null;
            }

            conversation.LastUsed = time.GetTimestamp();
            turn = current;
        }

        return await turn.ReadAsync(after, limits.PollFor, time, cancellationToken);
    }

    /// <summary>The asking admin's answer to an open confirmation; false when it isn't theirs or isn't open.</summary>
    public bool Confirm(Guid userId, Guid turnId, Guid confirmId, bool accept)
    {
        lock (gate)
        {
            return byUser.TryGetValue(userId, out var conversation)
                && conversation.Current is { } turn
                && turn.Id == turnId
                && turn.Answer(confirmId, accept);
        }
    }

    /// <summary>Ends the admin's conversation, its question included, so the next one starts afresh.</summary>
    public void Forget(Guid userId)
    {
        lock (gate)
        {
            if (byUser.Remove(userId, out var conversation))
            {
                End(conversation);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        Conversation[] all;
        lock (gate)
        {
            pending = [.. running];
            all = [.. byUser.Values];
            byUser.Clear();
        }

        await stopping.CancelAsync();
        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var conversation in all)
        {
            await ReleaseAsync(conversation);
        }

        stopping.Dispose();
        answering.Dispose();
    }

    private async Task AnswerAsync(Conversation conversation, Turn turn, string question)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, conversation.Stop.Token);
        try
        {
            await answering.WaitAsync(stop.Token);
            try
            {
                turn.Add("started", "Thinking.");
                conversation.Tools ??= await toolSets(conversation.Session, (request, ct) => ConfirmAsync(conversation, turn, request, ct), stop.Token);
                conversation.Chat ??= new ChatSession(model, conversation.Tools.Tools, chat, new TurnWriter(conversation), conversation.Clock);
                var answer = await conversation.Chat.AskAsync(question, stop.Token);
                turn.End("answer", string.IsNullOrWhiteSpace(answer) ? "The model gave no answer; try asking again." : answer);
            }
            finally
            {
                answering.Release();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            turn.End("error", "The conversation was closed before the answer.");
        }
        catch (Exception e)
        {
            // The admin sees a plain failure; the detail goes to the service's log only.
            LogTurnFailed(logger, e);
            turn.End("error", "The assistant failed while answering; try again shortly.");
        }
        finally
        {
            bool ended;
            lock (gate)
            {
                conversation.Running = false;
                conversation.LastUsed = time.GetTimestamp();
                ended = conversation.Ended;
                admitted--;
            }

            if (ended)
            {
                await ReleaseAsync(conversation);
            }
        }
    }

    // The confirmation goes to the turn running when the tool asks, which is the conversation's current one.
    private async ValueTask<ElicitResult> ConfirmAsync(Conversation conversation, Turn first, ElicitRequestParams? request, CancellationToken cancellationToken)
    {
        Turn turn;
        lock (gate)
        {
            turn = conversation.Current ?? first;
        }

        conversation.Clock.Hold();
        try
        {
            var (id, answer) = turn.Ask(request?.Message ?? "Confirm this action?");
            bool accepted;
            try
            {
                accepted = await answer.WaitAsync(limits.ConfirmFor, time, cancellationToken);
                turn.Add("decided", accepted ? "Confirmed" : "Declined", id);
            }
            catch (TimeoutException)
            {
                turn.Expire(id);
                accepted = false;
                var minutes = limits.ConfirmFor.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture);
                turn.Add("decided", $"Declined: no answer within {minutes} min.", id);
            }

            return accepted
                ? new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) } }
                : new ElicitResult { Action = "decline" };
        }
        finally
        {
            conversation.Clock.Release();
        }
    }

    // Under the lock.
    private void EndIdle(long now)
    {
        foreach (var idle in byUser.Values.Where(c => !c.Running && time.GetElapsedTime(c.LastUsed, now) > limits.IdleAfter).ToList())
        {
            byUser.Remove(idle.UserId);
            End(idle);
        }
    }

    // Under the lock; false when every conversation has a question running.
    private bool EndLeastRecentlyUsed()
    {
        var oldest = byUser.Values.Where(c => !c.Running).MinBy(c => c.LastUsed);
        if (oldest is null)
        {
            return false;
        }

        byUser.Remove(oldest.UserId);
        End(oldest);
        return true;
    }

    // Under the lock: a running question is cancelled and releases the tools when it ends.
    private void End(Conversation conversation)
    {
        conversation.Ended = true;
        conversation.Session.Cookie = null;
        conversation.Stop.Cancel();
        if (!conversation.Running)
        {
            _ = ReleaseAsync(conversation);
        }
    }

    private async Task ReleaseAsync(Conversation conversation)
    {
        var tools = conversation.Tools;
        conversation.Tools = null;
        conversation.Chat = null;
        try
        {
            if (tools is not null)
            {
                await tools.DisposeAsync();
            }
        }
        catch (Exception e)
        {
            LogReleaseFailed(logger, e);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "An assistant question failed.")]
    private static partial void LogTurnFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing a conversation's tools failed.")]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception);
}
