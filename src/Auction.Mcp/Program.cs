using Auction.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// The operations MCP server (ADR-0006): stdio carries the protocol, so every log line goes to stderr.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);

McpSettings settings;
try
{
    settings = McpSettings.FromEnvironment(Environment.GetEnvironmentVariable);
}
catch (InvalidOperationException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 2;
}

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new AdminApiLimits());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler { UseCookies = true, CookieContainer = new() })
{
    BaseAddress = settings.ApiBaseUrl,
    Timeout = TimeSpan.FromSeconds(30),
});
builder.Services.AddSingleton<AdminApi>();
builder.Services.AddMcpServer().WithStdioServerTransport().WithAuctionTools();

await builder.Build().RunAsync();
return 0;
