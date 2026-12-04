using Auction.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Auction.Ops.Assistant;

/// <summary>A conversation's tools: the operations MCP server in process, acting with the admin's own session.</summary>
internal sealed class McpToolSet : IToolSet
{
    private readonly InProcessConnection connection;

    private McpToolSet(InProcessConnection connection, IReadOnlyList<AITool> tools)
    {
        this.connection = connection;
        Tools = tools;
    }

    public IReadOnlyList<AITool> Tools { get; }

    public static async Task<IToolSet> CreateAsync(
        HttpClient api,
        DelegatedSession session,
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> confirm,
        CancellationToken cancellationToken)
    {
        var options = new McpClientOptions { Handlers = new McpClientHandlers { ElicitationHandler = confirm } };
        var connection = await InProcessServer.ConnectAsync(api, session, options, cancellationToken);
        try
        {
            var tools = await connection.Client.ListToolsAsync(cancellationToken: cancellationToken);
            return new McpToolSet(connection, [.. tools]);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
