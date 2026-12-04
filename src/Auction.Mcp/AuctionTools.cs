using Microsoft.Extensions.DependencyInjection;

namespace Auction.Mcp;

/// <summary>The tool set, registered the same way by the stdio server and the in-memory tests.</summary>
internal static class AuctionTools
{
    public static IMcpServerBuilder WithAuctionTools(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithTools<ReadTools>().WithTools<WriteTools>();
    }
}
