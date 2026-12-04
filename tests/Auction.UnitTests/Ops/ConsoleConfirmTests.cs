using System.Text.Json;
using Auction.Ops;
using ModelContextProtocol.Protocol;

namespace Auction.UnitTests.Ops;

/// <summary>The console's answer to a confirmation (ADR-0006): only "y" or "yes" accepts; anything else declines.</summary>
public sealed class ConsoleConfirmTests
{
    [Theory]
    [InlineData("y", true)]
    [InlineData("YES", true)]
    [InlineData(" yes ", true)]
    [InlineData("", false)]
    [InlineData("n", false)]
    [InlineData("sure", false)]
    public async Task Only_y_or_yes_accepts(string typed, bool accepted)
    {
        var output = new StringWriter();
        var confirm = new ConsoleConfirm(new StringReader(typed + "\n"), output, new AnswerClock(TimeProvider.System));

        var result = await confirm.AnswerAsync(new ElicitRequestParams { Message = "Reset the demo?" }, TestContext.Current.CancellationToken);

        Assert.Equal(accepted ? "accept" : "decline", result.Action);
        Assert.Equal(accepted, result.Content is { } content && content["confirm"].ValueKind == JsonValueKind.True);
        Assert.Contains("Reset the demo? [y/N]", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_end_of_input_declines()
    {
        var confirm = new ConsoleConfirm(new StringReader(""), TextWriter.Null, new AnswerClock(TimeProvider.System));

        var result = await confirm.AnswerAsync(new ElicitRequestParams { Message = "Reset the demo?" }, TestContext.Current.CancellationToken);

        Assert.Equal("decline", result.Action);
    }

    [Fact]
    public async Task The_answer_wait_is_held_while_the_operator_decides()
    {
        var clock = new AnswerClock(TimeProvider.System);
        using var wait = clock.Start(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        var confirm = new ConsoleConfirm(new SlowReader("y", TimeSpan.FromMilliseconds(400)), TextWriter.Null, clock);

        var result = await confirm.AnswerAsync(new ElicitRequestParams { Message = "Reset the demo?" }, TestContext.Current.CancellationToken);

        Assert.Equal("accept", result.Action);
        Assert.False(wait.IsCancellationRequested);
    }

    private sealed class SlowReader(string line, TimeSpan delay) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return line;
        }
    }
}
