using System.Diagnostics;
using Auction.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Auction.Engine;

/// <summary>
/// Drives every time-based transition: Scheduled → Active at the start, and Active or Suspended → Closed
/// at the end. Polls every <see cref="EngineOptions.SweepInterval"/>; safe to run on several instances.
/// Every <see cref="EngineOptions.KeySweepInterval"/> it also deletes expired idempotency records.
/// </summary>
public sealed partial class CloseWorker(AuctionEngine engine, EngineOptions options, ILogger<CloseWorker> logger) : BackgroundService
{
    private const int MaxBatchesPerPass = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.CloseWorkerEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.SweepInterval);
        long? lastKeySweep = null;
        do
        {
            await SweepUntilCaughtUpAsync(stoppingToken);
            if (lastKeySweep is not { } last || Stopwatch.GetElapsedTime(last) >= options.KeySweepInterval)
            {
                // A capped pass sweeps again on the next tick, so a backlog can't outgrow the hourly pass.
                var capped = await SweepExpiredKeysAsync(stoppingToken);
                lastKeySweep = capped ? null : Stopwatch.GetTimestamp();
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Whether the pass stopped at its cap.
    private async Task<bool> SweepExpiredKeysAsync(CancellationToken stoppingToken)
    {
        try
        {
            var pass = await engine.SweepExpiredKeysAsync(stoppingToken);
            if (pass.Total > 0)
            {
                LogKeysSwept(logger, pass.Total, pass.Capped);
            }

            return pass.Capped;
        }
        catch (NpgsqlException e)
        {
            LogKeySweepFailed(logger, e);
            return false;
        }
    }

    private async Task SweepUntilCaughtUpAsync(CancellationToken stoppingToken)
    {
        try
        {
            // A capped pass leaves the rest for the next tick.
            var pass = await Batches.DrainAsync(
                async ct => await engine.AdvanceDueAuctionsAsync(ct), options.SweepBatchSize, MaxBatchesPerPass, stoppingToken);
            if (pass.Total > 0)
            {
                LogAdvanced(logger, pass.Total, pass.Capped);
            }
        }
        catch (NpgsqlException e)
        {
            // The next tick tries again; a database outage must not stop the worker.
            LogSweepFailed(logger, e);
        }
    }

    [LoggerMessage(1, LogLevel.Information, "Advanced {Count} due auctions (pass capped: {Capped})")]
    private static partial void LogAdvanced(ILogger logger, long count, bool capped);

    [LoggerMessage(2, LogLevel.Warning, "Sweep for due auctions failed; retrying on the next tick")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(3, LogLevel.Information, "Deleted {Count} expired idempotency records (pass capped: {Capped})")]
    private static partial void LogKeysSwept(ILogger logger, long count, bool capped);

    [LoggerMessage(4, LogLevel.Warning, "Sweep for expired idempotency records failed; retrying on the next tick")]
    private static partial void LogKeySweepFailed(ILogger logger, Exception exception);
}
