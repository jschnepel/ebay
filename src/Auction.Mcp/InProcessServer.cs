using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Auction.Mcp;

/// <summary>
/// The MCP server inside the caller's process (ADR-0008), joined to a client by in-memory pipes: the same tools, bounds
/// and confirmation gate as the stdio server, acting with an admin's <see cref="DelegatedSession"/>.
/// </summary>
public static class InProcessServer
{
    /// <summary>
    /// A server calling the API through <paramref name="api"/>, which must not keep cookies of its own (its base address
    /// is the API's, with any PATH_BASE and a trailing slash), and a client connected to it.
    /// </summary>
    public static async Task<InProcessConnection> ConnectAsync(
        HttpClient api, DelegatedSession session, McpClientOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        var baseAddress = api.BaseAddress ?? throw new ArgumentException("The API client needs a base address.", nameof(api));

        // The operator credentials are never used: a delegated AdminApi doesn't sign in.
        var admin = new AdminApi(api, new McpSettings(baseAddress, string.Empty, string.Empty), new AdminApiLimits(), TimeProvider.System, session);
        var toServer = new Pipe();
        var toClient = new Pipe();
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Services.AddSingleton(admin);
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream())
            .WithAuctionTools();
        var host = builder.Build();
        try
        {
            await host.StartAsync(cancellationToken);
            var transport = new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream(), NullLoggerFactory.Instance);
            var client = await McpClient.CreateAsync(transport, options, NullLoggerFactory.Instance, cancellationToken);
            return new InProcessConnection(client, host, admin);
        }
        catch
        {
            host.Dispose();
            admin.Dispose();
            throw;
        }
    }
}

/// <summary>A connected client and the in-process server behind it; disposing it stops both.</summary>
public sealed class InProcessConnection : IAsyncDisposable
{
    private readonly IHost host;
    private readonly IDisposable admin;

    internal InProcessConnection(McpClient client, IHost host, IDisposable admin)
    {
        Client = client;
        this.host = host;
        this.admin = admin;
    }

    public McpClient Client { get; }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await host.StopAsync(stop.Token);
        host.Dispose();
        admin.Dispose();
    }
}
