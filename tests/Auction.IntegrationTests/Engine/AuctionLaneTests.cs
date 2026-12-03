using System.Diagnostics;
using Auction.Domain;
using Auction.Engine;
using Auction.IntegrationTests.Database;
using Npgsql;
using static Auction.IntegrationTests.Engine.EngineScenario;

namespace Auction.IntegrationTests.Engine;

/// <summary>
/// Each auction has its own lane in front of the shared connection pool (REL-01): a command waits in its
/// auction's lane, in memory, until the one ahead of it finishes, so a busy auction holds one connection
/// at most and can't use up the pool every other auction needs.
/// </summary>
public sealed class AuctionLaneTests(MigratedDatabase db)
{
    // Small enough that a handful of commands stuck behind one row lock would take every connection.
    private const int SmallPool = 4;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_busy_auction_leaves_connections_for_bids_on_other_auctions()
    {
        await using var pool = SmallPoolDataSource();
        var engine = new AuctionEngine(pool, new EngineOptions());
        var busy = await ActiveAsync(db, engine);
        var quiet = await ActiveAsync(db, engine);

        CommandOutcome[] waiting;
        await using (var holder = await LockHolder.HoldAsync(db, busy))
        {
            var queued = Enumerable.Range(0, SmallPool * 5).Select(i => BidAsync(engine, UserId.New(), busy, 1_500 + (i * 100))).ToList();
            // Without lanes, these bids would by now hold every pooled connection while they wait for the row lock.
            await Task.Delay(500, _ct);

            var clock = Stopwatch.StartNew();
            var elsewhere = await BidAsync(engine, UserId.New(), quiet, 1_500);
            clock.Stop();

            Assert.Equal(CommandError.None, elsewhere.Error);
            // Under the 2 s lock timeout, which is how long a bid would wait for a connection without lanes.
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
            await holder.CommitAsync(_ct);
            waiting = await Task.WhenAll(queued);
        }

        // Once the lock is free the lane lets them through one at a time; none breaks a rule.
        Assert.All(waiting, o => Assert.Contains(o.Error, new[] { CommandError.None, CommandError.BelowMinimum, CommandError.Busy }));
        Assert.Contains(waiting, o => o.Succeeded);
    }

    [Fact]
    public async Task A_full_lane_refuses_at_once_with_a_retryable_busy_and_records_nothing()
    {
        var engine = db.CreateEngine(new EngineOptions { LaneQueueLimit = 2, LockTimeout = TimeSpan.FromSeconds(30) });
        var id = await ActiveAsync(db, engine);
        var contexts = Enumerable.Range(0, 5).Select(_ => As(UserId.New())).ToList();

        CommandOutcome[] refusedAtOnce;
        CommandOutcome[] all;
        await using (var holder = await LockHolder.HoldAsync(db, id))
        {
            // One runs (waiting for the row lock), two wait in the lane, and the last two have no room. Each call
            // enters its lane before its first await, so the order of the calls is the order in the lane.
            var bids = contexts.Select((c, i) => engine.PlaceBidAsync(c, id, new Money(1_500 + (i * 100)), _ct)).ToList();
            await Task.Delay(500, _ct);
            refusedAtOnce = await Task.WhenAll(bids.Where(b => b.IsCompleted));
            await holder.CommitAsync(_ct);
            all = await Task.WhenAll(bids);
        }

        Assert.Equal(2, refusedAtOnce.Length);
        Assert.All(refusedAtOnce, o => Assert.Equal(CommandError.Busy, o.Error));

        // Busy is never recorded under the key, so the same request succeeds when tried again.
        var refusedIndex = Array.FindIndex(all, o => o.Error == CommandError.Busy);
        var retried = await engine.PlaceBidAsync(contexts[refusedIndex], id, new Money(10_000), _ct);
        Assert.Equal((CommandError.None, false), (retried.Error, retried.Replayed));
    }

    [Fact]
    public async Task A_command_that_waits_in_its_lane_past_the_wait_limit_gets_busy()
    {
        var engine = db.CreateEngine(new EngineOptions { LaneWaitTimeout = TimeSpan.FromMilliseconds(300), LockTimeout = TimeSpan.FromSeconds(30), MaxAttempts = 1 });
        var id = await ActiveAsync(db, engine);

        await using var holder = await LockHolder.HoldAsync(db, id);
        var running = BidAsync(engine, UserId.New(), id, 1_500);
        var clock = Stopwatch.StartNew();
        var behind = await BidAsync(engine, UserId.New(), id, 1_600);
        clock.Stop();

        Assert.Equal(CommandError.Busy, behind.Error);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
        Assert.False(running.IsCompleted, "the command ahead should still be waiting for the row lock");
        await holder.CommitAsync(_ct);
        Assert.Equal(CommandError.None, (await running).Error);
    }

    [Fact]
    public async Task A_lane_is_removed_once_its_auction_has_no_command_in_flight()
    {
        var lanes = new AuctionLanes(queueLimit: 10, TimeSpan.FromSeconds(5));
        using var release = new SemaphoreSlim(0);
        var auctions = Enumerable.Range(0, 20).Select(_ => AuctionId.New()).ToList();

        var running = auctions.SelectMany(id => Enumerable.Range(0, 3).Select(_ => lanes.RunAsync(id, () => HeldUntilAsync(release), _ct))).ToList();
        Assert.Equal(auctions.Count, lanes.Count);

        release.Release(running.Count);
        await Task.WhenAll(running);
        Assert.Equal(0, lanes.Count);
    }

    [Fact]
    public async Task A_waiter_that_times_out_or_is_cancelled_leaves_no_lane_behind()
    {
        var lanes = new AuctionLanes(queueLimit: 10, TimeSpan.FromMilliseconds(500));
        using var release = new SemaphoreSlim(0);
        var id = AuctionId.New();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);

        var running = lanes.RunAsync(id, () => HeldUntilAsync(release), _ct);
        var timedOut = await lanes.RunAsync(id, () => HeldUntilAsync(release), _ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(100)); // before the 500 ms wait limit
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lanes.RunAsync(id, () => HeldUntilAsync(release), cancel.Token));

        Assert.Equal(CommandError.Busy, timedOut.Error);
        release.Release();
        await running;
        Assert.Equal(0, lanes.Count);
    }

    // A command that runs until the test releases it.
    private async Task<CommandOutcome> HeldUntilAsync(SemaphoreSlim release)
    {
        await release.WaitAsync(_ct);
        return new CommandOutcome();
    }

    private NpgsqlDataSource SmallPoolDataSource() =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ConnectionStringFor(MigratedDatabase.Engine)) { MaxPoolSize = SmallPool }.ConnectionString);
}
