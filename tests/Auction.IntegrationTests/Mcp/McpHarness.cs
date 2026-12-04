using System.IO.Pipelines;
using Auction.IntegrationTests.Api;
using Auction.IntegrationTests.Database;
using Auction.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Auction.IntegrationTests.Mcp;

/// <summary>
/// The MCP server and a client joined by in-memory pipes, the server calling the in-process API as an admin, so the
/// tests exercise the real protocol, tool schemas and authorization without a child process.
/// </summary>
internal static class McpHarness
{
    private const string Password = "operator-pass-for-tests";

    /// <summary>A client for a new admin account; a null <paramref name="elicit"/> means the client can't confirm anything.</summary>
    public static async Task<McpSession> StartAsync(
        MigratedDatabase db, ApiHost api, Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicit = null)
    {
        var email = await db.InsertPasswordAccountAsync("admin", Password);
        var admin = new AdminApi(api.Anonymous(), new McpSettings(new Uri("https://localhost"), email, Password), new AdminApiLimits(), TimeProvider.System);
        return await StartAsync(admin, elicit);
    }

    public static async Task<McpSession> StartAsync(
        AdminApi api, Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicit = null)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddSingleton(api);
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream())
            .WithAuctionTools();
        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var options = new McpClientOptions();
        if (elicit is not null)
        {
            options.Handlers = new McpClientHandlers { ElicitationHandler = elicit };
        }

        var transport = new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream(), NullLoggerFactory.Instance);
        var client = await McpClient.CreateAsync(transport, options, NullLoggerFactory.Instance, TestContext.Current.CancellationToken);
        return new McpSession(client, host, api);
    }
}

/// <summary>One connected client and the server behind it.</summary>
internal sealed class McpSession(McpClient client, IHost host, AdminApi api) : IAsyncDisposable
{
    public McpClient Client => client;

    /// <summary>The admin client the server uses, for reading state around a tool call.</summary>
    public AdminApi Api => api;

    public async Task<(bool IsError, string Text)> CallAsync(string tool, IReadOnlyDictionary<string, object?>? arguments = null)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        return (result.IsError == true, text);
    }

    public async ValueTask DisposeAsync()
    {
        await client.DisposeAsync();
        await host.StopAsync(TestContext.Current.CancellationToken);
        host.Dispose();
        api.Dispose();
    }
}
