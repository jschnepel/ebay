using Auction.Ops;
using Auction.Ops.Assistant;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using OllamaSharp;

// The operator console (ADR-0006): a local model answering through the operations MCP server's tools. With "serve" it
// is the Admin area's assistant service instead (ADR-0008), and "health" probes that service.
const int MaxTurns = 1_000;

switch (args.FirstOrDefault())
{
    case "serve":
        return await AssistantServer.ServeAsync(args[1..]);
    case "health":
        return await AssistantServer.ProbeAsync();
}

OpsSettings settings;
try
{
    settings = OpsSettings.FromEnvironment(Environment.GetEnvironmentVariable);
}
catch (InvalidOperationException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

var server = new Dictionary<string, string?>
{
    // The server's own informational logs would interleave with the chat; warnings and errors still show.
    ["Logging__LogLevel__Default"] = "Warning",

    // The SDK logs every failed tool call with a stack trace; the model already reports the failure in its answer.
    ["Logging__LogLevel__ModelContextProtocol"] = "Critical",
};
foreach (var name in OpsSettings.ServerVariables)
{
    server[name] = Environment.GetEnvironmentVariable(name);
}

var clock = new AnswerClock(TimeProvider.System);
var confirm = new ConsoleConfirm(Console.In, Console.Out, clock);
var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "auction-mcp",
    Command = settings.McpCommand,
    Arguments = [.. settings.McpArguments],
    EnvironmentVariables = server,
    StandardErrorLines = line => Console.Error.WriteLine(line),
});
await using var mcp = await McpClient.CreateAsync(
    transport, new McpClientOptions { Handlers = new McpClientHandlers { ElicitationHandler = confirm.AnswerAsync } }, NullLoggerFactory.Instance, stop.Token);
var tools = await mcp.ListToolsAsync(cancellationToken: stop.Token);

using var model = new OllamaApiClient(settings.OllamaUrl, settings.Model);
var session = new ChatSession(model, [.. tools], new ChatLimits(), Console.Out, clock);
await Console.Out.WriteLineAsync($"Operator console: {tools.Count} tools, model {settings.Model}. Ask a question; an empty line or 'exit' quits.");

for (var turn = 0; turn < MaxTurns && !stop.IsCancellationRequested; turn++)
{
    await Console.Out.WriteAsync("> ");
    var question = await Console.In.ReadLineAsync(stop.Token);
    if (string.IsNullOrWhiteSpace(question) || question.Trim() == "exit")
    {
        break;
    }

    await Console.Out.WriteLineAsync(await session.AskAsync(question, stop.Token));
}

return 0;
