using Auction.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace Auction.Ops.Assistant;

/// <summary>The tools one conversation's model may call, released with the conversation.</summary>
internal interface IToolSet : IAsyncDisposable
{
    IReadOnlyList<AITool> Tools { get; }
}

/// <summary>
/// Makes a conversation's tools: acting with <paramref name="session"/>, and asking <paramref name="confirm"/> before
/// every write.
/// </summary>
internal delegate Task<IToolSet> ToolSetFactory(
    DelegatedSession session,
    Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> confirm,
    CancellationToken cancellationToken);
