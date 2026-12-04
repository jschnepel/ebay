namespace Auction.Ops;

/// <summary>Where the model and the MCP server are, read from the environment with defaults for a local run.</summary>
internal sealed record OpsSettings(Uri OllamaUrl, string Model, string McpCommand, IReadOnlyList<string> McpArguments)
{
    /// <summary>The variables the MCP server reads, handed on to it.</summary>
    public static readonly string[] ServerVariables = ["AUCTION_API_URL", "OPERATOR_EMAIL", "OPERATOR_PASSWORD"];

    public static OpsSettings FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var url = Or(read("OLLAMA_URL"), "http://localhost:11434");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var ollama))
        {
            throw new InvalidOperationException("Set OLLAMA_URL to Ollama's absolute address, for example http://localhost:11434.");
        }

        var arguments = Or(read("MCP_ARGS"), "Auction.Mcp.dll").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new OpsSettings(ollama, Or(read("OPS_MODEL"), "auction-operator"), Or(read("MCP_COMMAND"), "dotnet"), arguments);
    }

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
