using System.Text;
using Auction.Mcp;

namespace Auction.Ops.Assistant;

/// <summary>
/// One admin's conversation: their session, the chat with its history and tools, and the turn being answered. Its
/// state is changed under <see cref="Conversations"/>' lock; the chat is used by one turn at a time.
/// </summary>
internal sealed class Conversation(Guid userId, TimeProvider time)
{
    public Guid UserId { get; } = userId;

    public DelegatedSession Session { get; } = new();

    public AnswerClock Clock { get; } = new(time);

    public CancellationTokenSource Stop { get; } = new();

    public IToolSet? Tools { get; set; }

    public ChatSession? Chat { get; set; }

    public Turn? Current { get; set; }

    public bool Running { get; set; }

    public bool Ended { get; set; }

    public long LastUsed { get; set; }
}

/// <summary>Turns the chat's "→ tool(args)" lines into <c>tool</c> events of the conversation's current turn.</summary>
internal sealed class TurnWriter(Conversation conversation) : TextWriter
{
    private readonly StringBuilder line = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        if (value == '\n')
        {
            Flush();
            return;
        }

        if (value != '\r')
        {
            line.Append(value);
        }
    }

    public override void WriteLine(string? value)
    {
        Write(value);
        Flush();
    }

    public override Task WriteLineAsync(string? value)
    {
        WriteLine(value);
        return Task.CompletedTask;
    }

    public override void Flush()
    {
        if (line.Length > 0)
        {
            conversation.Current?.Add("tool", line.ToString());
            line.Clear();
        }
    }
}
