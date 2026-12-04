using Auction.Ops;
using Microsoft.Extensions.AI;

namespace Auction.UnitTests.Ops;

/// <summary>The console's chat (ADR-0006): every tool call shown, and each question bounded in calls, length, history and time.</summary>
public sealed class ChatSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_tool_call_is_printed_with_its_name_and_arguments()
    {
        var model = new ScriptedChatClient()
            .ThenCall("get_health")
            .ThenCall("get_auction", new Dictionary<string, object?> { ["auctionId"] = "abc" })
            .ThenSay("All good.");
        var output = new StringWriter();
        var session = new ChatSession(model, [Tool("get_health"), Tool("get_auction")], new ChatLimits(), output);

        var answer = await session.AskAsync("How is it?", Ct);

        Assert.Equal("All good.", answer);
        Assert.Contains("→ get_health()", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("""→ get_auction({"auctionId":"abc"})""", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_model_that_keeps_calling_tools_stops_after_8_calls()
    {
        var calls = 0;
        var tool = AIFunctionFactory.Create(() => ++calls, "get_health");
        var session = new ChatSession(new ScriptedChatClient { EndlessTool = "get_health" }, [tool], new ChatLimits(), TextWriter.Null);

        _ = await session.AskAsync("Check health forever", Ct);

        Assert.InRange(calls, 1, 8);
    }

    [Fact]
    public async Task A_question_over_2000_characters_is_refused_without_calling_the_model()
    {
        var model = new ScriptedChatClient();
        var session = new ChatSession(model, [], new ChatLimits(), TextWriter.Null);

        var answer = await session.AskAsync(new string('x', 2_001), Ct);

        Assert.Equal("That question is too long (limit 2,000 characters).", answer);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task History_keeps_the_system_prompt_and_at_most_20_messages()
    {
        var model = new ScriptedChatClient();
        var session = new ChatSession(model, [], new ChatLimits(), TextWriter.Null);

        for (var turn = 0; turn < 15; turn++)
        {
            _ = await session.AskAsync($"Question {turn}", Ct);
        }

        var last = model.Requests[^1];
        Assert.Equal(ChatRole.System, last[0].Role);
        Assert.Equal(SystemPrompt.Text, last[0].Text);
        Assert.InRange(last.Count, 2, 21);
        Assert.Equal(ChatRole.User, last[1].Role);
        Assert.Equal("Question 14", last[^1].Text);
    }

    [Fact]
    public async Task A_slow_model_gets_the_timeout_answer_and_the_session_goes_on()
    {
        var limits = new ChatLimits(AnswerWait: TimeSpan.FromMilliseconds(50));
        var session = new ChatSession(new ScriptedChatClient { Stall = true }, [], limits, TextWriter.Null);

        var answer = await session.AskAsync("Anyone there?", Ct);

        Assert.Equal("The model did not answer within 0 s.", answer);
    }

    [Fact]
    public async Task Cancelling_the_question_is_not_reported_as_a_timeout()
    {
        using var cancel = new CancellationTokenSource();
        var session = new ChatSession(new ScriptedChatClient { Stall = true }, [], new ChatLimits(), TextWriter.Null);

        cancel.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.AskAsync("Anyone there?", cancel.Token));
    }

    [Fact]
    public async Task A_model_that_fails_gets_a_plain_answer_and_the_session_goes_on()
    {
        var model = new ScriptedChatClient { Failure = new HttpRequestException("Connection refused") };
        var session = new ChatSession(model, [], new ChatLimits(), TextWriter.Null);

        var answer = await session.AskAsync("Anyone there?", Ct);
        model.Failure = null;
        _ = await session.AskAsync("And now?", Ct);

        Assert.Equal("The model or its tools failed: Connection refused", answer);
        Assert.DoesNotContain(model.Requests[^1], m => m.Text == "Anyone there?");
    }

    [Fact]
    public async Task Time_spent_confirming_does_not_count_against_the_answer_wait()
    {
        var clock = new AnswerClock(TimeProvider.System);
        var confirmSlowly = AIFunctionFactory.Create(
            async () =>
            {
                clock.Hold();
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400), Ct);
                }
                finally
                {
                    clock.Release();
                }

                return "Done.";
            },
            "suspend_auction");
        var model = new ScriptedChatClient().ThenCall("suspend_auction").ThenSay("Suspended.");
        var session = new ChatSession(model, [confirmSlowly], new ChatLimits(AnswerWait: TimeSpan.FromMilliseconds(150)), TextWriter.Null, clock);

        var answer = await session.AskAsync("Suspend it.", Ct);

        Assert.Equal("Suspended.", answer);
    }

    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => "{}", name);
}
