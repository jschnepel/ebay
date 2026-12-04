namespace Auction.Mcp;

/// <summary>Where the API is and the operator account the server signs in as (ADR-0006), read from the environment.</summary>
internal sealed record McpSettings(Uri ApiBaseUrl, string OperatorEmail, string OperatorPassword)
{
    public const string DefaultOperatorEmail = "operator@auction.test";

    // URL paths use "/" on every platform.
    private const char UrlSeparator = '/';

    /// <summary>Reads <c>AUCTION_API_URL</c>, <c>OPERATOR_EMAIL</c> and <c>OPERATOR_PASSWORD</c>; throws naming a missing one.</summary>
    public static McpSettings FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var url = read("AUCTION_API_URL");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var baseUrl))
        {
            throw new InvalidOperationException(
                "Set AUCTION_API_URL to the API's absolute address with any PATH_BASE, for example http://localhost:8080 or http://api:8080/projects/auction.");
        }

        var password = read("OPERATOR_PASSWORD");
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("Set OPERATOR_PASSWORD to the operator account's password (deploy/.demo-credentials).");
        }

        // Ends with a slash, so the API's paths resolve under a site's PATH_BASE instead of replacing it.
        if (!baseUrl.AbsolutePath.EndsWith(UrlSeparator))
        {
            baseUrl = new UriBuilder(baseUrl) { Path = baseUrl.AbsolutePath + UrlSeparator }.Uri;
        }

        var email = read("OPERATOR_EMAIL");
        return new McpSettings(baseUrl, string.IsNullOrWhiteSpace(email) ? DefaultOperatorEmail : email, password);
    }
}
