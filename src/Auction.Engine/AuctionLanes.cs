using Auction.Domain;

namespace Auction.Engine;

/// <summary>
/// One lane per auction in front of the shared connection pool (REL-01). Commands on one auction run one at a
/// time on its row lock anyway, so only the command at the front of the lane takes a connection; the rest wait
/// here, in memory. A busy auction then holds one connection at most and can't use up the pool that every other
/// auction needs. Correctness still rests on the row lock: a lane only decides who asks for it next, so a second
/// engine instance, or the close worker, stays safe.
/// </summary>
/// <remarks>
/// A lane holds the running command and at most <c>queueLimit</c> waiting ones; past that, or after waiting
/// <c>waitTimeout</c>, a command gets <see cref="CommandError.Busy"/> without touching the database. A lane
/// exists only while a command for its auction is in flight, so memory stays bounded by the commands in flight.
/// </remarks>
public sealed class AuctionLanes
{
    private readonly int _queueLimit;
    private readonly TimeSpan _waitTimeout;
    private readonly Dictionary<AuctionId, Lane> _lanes = [];
    private readonly Lock _sync = new();

    public AuctionLanes(int queueLimit, TimeSpan waitTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(queueLimit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(waitTimeout, TimeSpan.Zero);
        _queueLimit = queueLimit;
        _waitTimeout = waitTimeout;
    }

    /// <summary>Lanes with a command in flight.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _lanes.Count;
            }
        }
    }

    public async Task<CommandOutcome> RunAsync(AuctionId auctionId, Func<Task<CommandOutcome>> command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (Enter(auctionId) is not { } lane)
        {
            return Busy();
        }

        try
        {
            if (!await lane.Gate.WaitAsync(_waitTimeout, cancellationToken))
            {
                return Busy();
            }

            try
            {
                return await command();
            }
            finally
            {
                lane.Gate.Release();
            }
        }
        finally
        {
            Leave(auctionId, lane);
        }
    }

    // Busy, like a lock timeout: nothing was recorded, so the caller may retry with the same key.
    private static CommandOutcome Busy() => new() { Error = CommandError.Busy };

    private Lane? Enter(AuctionId auctionId)
    {
        lock (_sync)
        {
            if (!_lanes.TryGetValue(auctionId, out var lane))
            {
                lane = new Lane();
                _lanes.Add(auctionId, lane);
            }

            // Users counts the running command and the waiting ones.
            if (lane.Users > _queueLimit)
            {
                return null;
            }

            lane.Users++;
            return lane;
        }
    }

    private void Leave(AuctionId auctionId, Lane lane)
    {
        lock (_sync)
        {
            lane.Users--;
            if (lane.Users == 0)
            {
                _lanes.Remove(auctionId);
                lane.Dispose();
            }
        }
    }

    // Disposed only once no command runs or waits in it (Users is 0), so no waiter can still be inside WaitAsync.
    private sealed class Lane : IDisposable
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public int Users { get; set; }

        public void Dispose() => Gate.Dispose();
    }
}
