using System.Diagnostics;
using Auction.Domain;
using Auction.Engine;
using Auction.IntegrationTests.Database;
using static Auction.IntegrationTests.Engine.EngineScenario;

namespace Auction.IntegrationTests.Engine;

/// <summary>
/// A command that keeps timing out on the row lock is tried exactly <c>MaxAttempts</c> times, read from the
/// transaction span's <c>auction.attempts</c> tag (OBS-01).
/// </summary>
public sealed class RetryBoundTests(MigratedDatabase db)
{
    private const string TestSourceName = "Auction.IntegrationTests.RetryBound";
    private static readonly ActivitySource TestSource = new(TestSourceName);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_command_that_keeps_hitting_lock_timeouts_is_tried_exactly_MaxAttempts_times(int maxAttempts)
    {
        var engine = db.CreateEngine(ShortAuctions with { LockTimeout = TimeSpan.FromMilliseconds(100), MaxAttempts = maxAttempts });
        var id = await ActiveAsync(db, engine);
        var spans = new List<Activity>();
        using var listener = Listen(spans);
        using var parent = TestSource.StartActivity("test");
        Assert.NotNull(parent);

        CommandOutcome outcome;
        await using (await LockHolder.HoldAsync(db, id))
        {
            outcome = await BidAsync(engine, UserId.New(), id, 1500);
        }

        Assert.Equal(CommandError.Busy, outcome.Error);
        Activity[] stopped;
        lock (spans)
        {
            stopped = [.. spans];
        }

        var span = Assert.Single(stopped, s => s.TraceId == parent.TraceId && s.OperationName == EngineTelemetry.TransactionSpan);
        Assert.Equal(maxAttempts, span.GetTagItem("auction.attempts"));
    }

    private static ActivityListener Listen(List<Activity> spans)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is EngineTelemetry.SourceName or TestSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
