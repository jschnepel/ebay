using Auction.Domain;
using Auction.IntegrationTests.Database;
using Npgsql;

namespace Auction.IntegrationTests.Engine;

/// <summary>Holds an auction's row lock from another transaction until it commits or is disposed.</summary>
internal sealed class LockHolder(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public static async Task<LockHolder> HoldAsync(MigratedDatabase db, AuctionId id)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await db.OpenAsync(MigratedDatabase.Engine);
        var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("SELECT 1 FROM auctions WHERE id = $1 FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id.Value });
        await command.ExecuteNonQueryAsync(ct);
        return new LockHolder(connection, transaction);
    }

    public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
    }
}
