using Auction.Domain;

namespace Auction.Api.Images;

/// <summary>
/// Deletes uploaded images nobody attached within an hour (UI-05), so they stop counting toward the quotas.
/// A blob that an attach links at the same moment can't be deleted: its foreign key serializes the two.
/// </summary>
internal sealed partial class ImageSweeper(ImageStore store, ILogger<ImageSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private const int MaxBatchesPerPass = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // Any deleted blob may mean a full batch with more behind it; a capped pass leaves the rest for the next tick.
                var pass = await Batches.DrainAsync(store.SweepAsync, fullBatch: 1, MaxBatchesPerPass, stoppingToken);
                if (pass.Capped)
                {
                    LogSweepCapped(logger, pass.Total);
                }
            }
            catch (Npgsql.NpgsqlException e)
            {
                LogSweepFailed(logger, e);
            }
        }
    }

    [LoggerMessage(2, LogLevel.Warning, "The image sweep deleted {Count} blobs and stopped at its cap; the rest wait for the next interval")]
    private static partial void LogSweepCapped(ILogger logger, long count);

    [LoggerMessage(1, LogLevel.Warning, "The image sweep failed; it tries again at the next interval")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
