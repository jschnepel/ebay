using Microsoft.Extensions.AI;

namespace Auction.UnitTests.Ops;

/// <summary>
/// A model that answers from a script and records what it was sent. With no script left it either keeps calling
/// <see cref="EndlessTool"/> (when set) or answers "ok"; with <see cref="Stall"/> it waits until cancelled.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<ChatResponse> script = new();
    private readonly List<IReadOnlyList<ChatMessage>> requests = [];
    private int calls;

    public IReadOnlyList<IReadOnlyList<ChatMessage>> Requests => requests;

    public string? EndlessTool { get; init; }

    public bool Stall { get; init; }

    /// <summary>When set, every request throws it, as a model that is down would.</summary>
    public Exception? Failure { get; set; }

    public ScriptedChatClient ThenCall(string tool, IDictionary<string, object?>? arguments = null)
    {
        script.Enqueue(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{script.Count}", tool, arguments)])));
        return this;
    }

    public ScriptedChatClient ThenSay(string text)
    {
        script.Enqueue(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        return this;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        requests.Add([.. messages]);
        cancellationToken.ThrowIfCancellationRequested();
        if (Failure is { } failure)
        {
            throw failure;
        }

        if (Stall)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        if (script.TryDequeue(out var next))
        {
            return next;
        }

        calls++;
        return EndlessTool is { } tool
            ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"endless-{calls}", tool)]))
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The console asks for whole answers.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
        // Nothing to release.
    }
}
