using Auction.Mcp;

namespace Auction.UnitTests.Mcp;

/// <summary>The MCP server's settings (ADR-0006): where the API is and who signs in, read from the environment.</summary>
public sealed class McpSettingsTests
{
    [Theory]
    [InlineData("http://api:8080", "http://api:8080/")]
    [InlineData("http://api:8080/projects/auction", "http://api:8080/projects/auction/")]
    [InlineData("http://api:8080/projects/auction/", "http://api:8080/projects/auction/")]
    public void The_api_address_ends_with_a_slash_so_paths_resolve_under_it(string configured, string expected)
    {
        var settings = McpSettings.FromEnvironment(name => name switch
        {
            "AUCTION_API_URL" => configured,
            "OPERATOR_PASSWORD" => "operator-pass",
            _ => null,
        });

        Assert.Equal(new Uri(expected), settings.ApiBaseUrl);
    }

    [Fact]
    public void A_missing_password_names_the_setting()
    {
        var failure = Assert.Throws<InvalidOperationException>(
            () => McpSettings.FromEnvironment(name => name == "AUCTION_API_URL" ? "http://api:8080" : null));

        Assert.Contains("OPERATOR_PASSWORD", failure.Message, StringComparison.Ordinal);
    }
}
