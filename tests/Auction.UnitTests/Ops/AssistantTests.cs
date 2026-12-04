using System.Text.Json;
using Auction.Mcp;
using Auction.Ops;
using Auction.Ops.Assistant;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace Auction.UnitTests.Ops;

/// <summary>
/// The admin assistant's conversations (ADR-0008): each question a turn whose events an admin reads, confirmations
/// answered only by the admin who asked, and every bound on questions, conversations and events.
/// </summary>
public sealed class AssistantTests
{
    private static readonly Guid Ann = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_question_ends_with_its_answer_after_each_tool_call()
    {
        var model = new ScriptedChatClient().ThenCall("get_health").ThenSay("All healthy.");
        await using var assistant = Create(model, new FakeTools());

        var turn = Started(assistant.Start(Ann, "cookie", "Is the site healthy?"));
        var events = await UntilDoneAsync(assistant, Ann, turn);

        Assert.Equal(["queued", "started", "tool", "answer"], events.Select(e => e.Kind));
        Assert.Equal("→ get_health()", events[2].Text);
        Assert.Equal("All healthy.", events[^1].Text);
        Assert.Equal([1, 2, 3, 4], events.Select(e => e.Seq));
    }

    [Fact]
    public async Task Reading_after_a_sequence_number_returns_only_later_events()
    {
        await using var assistant = Create(new ScriptedChatClient().ThenSay("Hi."), new FakeTools());
        var turn = Started(assistant.Start(Ann, "cookie", "Hello"));
        _ = await UntilDoneAsync(assistant, Ann, turn);

        var page = await assistant.ReadAsync(Ann, turn, after: 2, Ct);

        Assert.NotNull(page);
        Assert.True(page.Done);
        Assert.Equal(["answer"], page.Events.Select(e => e.Kind));
    }

    [Fact]
    public async Task A_confirmation_waits_for_the_asking_admin()
    {
        var model = new ScriptedChatClient().ThenCall("suspend_auction").ThenSay("Suspended.");
        var tools = new FakeTools();
        await using var assistant = Create(model, tools);
        var turn = Started(assistant.Start(Ann, "cookie", "Suspend it"));

        var confirm = await UntilAsync(assistant, Ann, turn, e => e.Kind == "confirm");
        Assert.Equal("Suspend 'Lamp' (Active)? Reason: test", confirm.Text);
        Assert.True(assistant.Confirm(Ann, turn, confirm.ConfirmId!.Value, accept: true));
        var events = await UntilDoneAsync(assistant, Ann, turn);

        Assert.Equal([true], tools.Decisions);
        Assert.Contains(events, e => e.Kind == "decided" && e.Text == "Confirmed" && e.ConfirmId == confirm.ConfirmId);
        Assert.Equal("Suspended.", events[^1].Text);
    }

    [Fact]
    public async Task A_confirmation_from_another_admin_is_refused()
    {
        var model = new ScriptedChatClient().ThenCall("suspend_auction").ThenSay("Done.");
        await using var assistant = Create(model, new FakeTools(), Limits() with { ConfirmWait = TimeSpan.FromMilliseconds(300) });
        var turn = Started(assistant.Start(Ann, "cookie", "Suspend it"));
        var confirm = await UntilAsync(assistant, Ann, turn, e => e.Kind == "confirm");

        Assert.False(assistant.Confirm(Bob, turn, confirm.ConfirmId!.Value, accept: true));
        Assert.Null(await assistant.ReadAsync(Bob, turn, after: 0, Ct));
        Assert.False(assistant.Confirm(Ann, turn, Guid.NewGuid(), accept: true));
    }

    [Fact]
    public async Task An_unanswered_confirmation_is_declined_after_the_wait()
    {
        var model = new ScriptedChatClient().ThenCall("suspend_auction").ThenSay("Not done.");
        var tools = new FakeTools();
        await using var assistant = Create(model, tools, Limits() with { ConfirmWait = TimeSpan.FromMilliseconds(100) });
        var turn = Started(assistant.Start(Ann, "cookie", "Suspend it"));

        var events = await UntilDoneAsync(assistant, Ann, turn);

        Assert.Equal([false], tools.Decisions);
        Assert.Contains(events, e => e.Kind == "decided" && e.Text.StartsWith("Declined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_second_question_while_one_runs_is_in_progress()
    {
        var model = new GatedChatClient();
        await using var assistant = Create(model, new FakeTools());
        _ = Started(assistant.Start(Ann, "cookie", "First"));

        Assert.IsType<StartResult.InProgress>(assistant.Start(Ann, "cookie", "Second"));
        Assert.IsType<StartResult.Started>(assistant.Start(Bob, "cookie", "Bob's"));
        model.Open();
    }

    [Fact]
    public async Task Questions_beyond_four_waiting_are_busy()
    {
        var model = new GatedChatClient();
        await using var assistant = Create(model, new FakeTools());

        for (var admin = 0; admin < 5; admin++)
        {
            Assert.IsType<StartResult.Started>(assistant.Start(Guid.NewGuid(), "cookie", "Question"));
        }

        Assert.IsType<StartResult.Busy>(assistant.Start(Guid.NewGuid(), "cookie", "One too many"));
        model.Open();
    }

    [Fact]
    public async Task The_session_cookie_is_updated_for_each_question()
    {
        var tools = new FakeTools();
        await using var assistant = Create(new ScriptedChatClient().ThenSay("One.").ThenSay("Two."), tools);
        _ = await UntilDoneAsync(assistant, Ann, Started(assistant.Start(Ann, "first-cookie", "One")));
        Assert.Equal("first-cookie", tools.Session?.Cookie);

        _ = await UntilDoneAsync(assistant, Ann, Started(assistant.Start(Ann, "second-cookie", "Two")));

        Assert.Equal("second-cookie", tools.Session?.Cookie);
        Assert.Equal(1, tools.Created);
    }

    [Fact]
    public async Task A_failed_model_ends_the_turn_with_an_error()
    {
        var model = new ScriptedChatClient { Failure = new InvalidOperationException("model exploded") };
        await using var assistant = Create(model, new FakeTools());

        var events = await UntilDoneAsync(assistant, Ann, Started(assistant.Start(Ann, "cookie", "Hello")));

        Assert.Equal("error", events[^1].Kind);
        Assert.DoesNotContain("exploded", events[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Conversations_beyond_the_limit_drop_the_least_recently_used()
    {
        await using var assistant = Create(new ScriptedChatClient(), new FakeTools(), Limits() with { Conversations = 2 });
        var first = Started(assistant.Start(Ann, "cookie", "One"));
        _ = await UntilDoneAsync(assistant, Ann, first);
        _ = await UntilDoneAsync(assistant, Bob, Started(assistant.Start(Bob, "cookie", "Two")));
        var carol = Guid.NewGuid();

        _ = await UntilDoneAsync(assistant, carol, Started(assistant.Start(carol, "cookie", "Three")));

        Assert.Null(await assistant.ReadAsync(Ann, first, after: 0, Ct));
    }

    [Fact]
    public async Task Events_beyond_the_limit_are_not_kept_but_the_answer_is()
    {
        var model = new ScriptedChatClient { EndlessTool = "get_health" };
        await using var assistant = Create(model, new FakeTools(), Limits() with { EventsPerTurn = 5 });

        var events = await UntilDoneAsync(assistant, Ann, Started(assistant.Start(Ann, "cookie", "Loop")));

        Assert.Equal(5, events.Count);
        Assert.Equal("answer", events[^1].Kind);
    }

    [Fact]
    public async Task Forgetting_a_conversation_ends_its_turn()
    {
        var tools = new FakeTools();
        await using var assistant = Create(new ScriptedChatClient().ThenSay("Hi."), tools);
        var turn = Started(assistant.Start(Ann, "cookie", "Hello"));
        _ = await UntilDoneAsync(assistant, Ann, turn);

        assistant.Forget(Ann);

        Assert.Null(await assistant.ReadAsync(Ann, turn, after: 0, Ct));
        await tools.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    private static AssistantLimits Limits() => new(PollWait: TimeSpan.FromMilliseconds(200));

    private static Conversations Create(IChatClient model, FakeTools tools, AssistantLimits? limits = null) =>
        new(model, tools.CreateAsync, limits ?? Limits(), new ChatLimits(), TimeProvider.System);

    private static Guid Started(StartResult result) => Assert.IsType<StartResult.Started>(result).TurnId;

    private static async Task<List<TurnEvent>> UntilDoneAsync(Conversations assistant, Guid user, Guid turn)
    {
        var events = new List<TurnEvent>();
        for (var poll = 0; poll < 100; poll++)
        {
            var page = await assistant.ReadAsync(user, turn, events.Count == 0 ? 0 : events[^1].Seq, Ct);
            Assert.NotNull(page);
            events.AddRange(page.Events);
            if (page.Done)
            {
                return events;
            }
        }

        throw new TimeoutException("The turn did not finish.");
    }

    private static async Task<TurnEvent> UntilAsync(Conversations assistant, Guid user, Guid turn, Func<TurnEvent, bool> match)
    {
        var after = 0;
        for (var poll = 0; poll < 100; poll++)
        {
            var page = await assistant.ReadAsync(user, turn, after, Ct);
            Assert.NotNull(page);
            if (page.Events.FirstOrDefault(match) is { } found)
            {
                return found;
            }

            after = page.Events.Count == 0 ? after : page.Events[^1].Seq;
        }

        throw new TimeoutException("The event never came.");
    }

    /// <summary>Tools standing in for the MCP server's: a read, and a write that asks for confirmation first.</summary>
    private sealed class FakeTools
    {
        public DelegatedSession? Session { get; private set; }

        public int Created { get; private set; }

        public List<bool> Decisions { get; } = [];

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IToolSet> CreateAsync(
            DelegatedSession session, Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> confirm, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Session = session;
            Created++;
            AITool[] tools =
            [
                AIFunctionFactory.Create(() => "healthy", "get_health"),
                AIFunctionFactory.Create(
                    async (CancellationToken ct) =>
                    {
                        var result = await confirm(new ElicitRequestParams { Message = "Suspend 'Lamp' (Active)? Reason: test" }, ct);
                        var yes = result.IsAccepted && result.Content?["confirm"].ValueKind == JsonValueKind.True;
                        Decisions.Add(yes);
                        return yes ? "Suspended." : "Not done.";
                    },
                    "suspend_auction"),
            ];
            return Task.FromResult<IToolSet>(new Set(tools, Disposed));
        }

        private sealed class Set(IReadOnlyList<AITool> tools, TaskCompletionSource disposed) : IToolSet
        {
            public IReadOnlyList<AITool> Tools => tools;

            public ValueTask DisposeAsync()
            {
                disposed.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A model that answers only once opened, so questions stay running.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Open() => gate.TrySetResult();

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await gate.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
