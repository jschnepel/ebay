using System.Diagnostics;

namespace Auction.Domain;

/// <summary>What one drain pass did: rows handled, batches run, and whether it stopped at its cap with work possibly left.</summary>
public readonly record struct DrainResult(long Total, int Batches, bool Capped);

/// <summary>
/// One bounded pass over a backlog that is worked in batches (ADR-0007 rule 2): batches run until one comes back
/// short of full, and never more than the cap, so a pass always ends; whatever is left waits for the next pass.
/// </summary>
public static class Batches
{
    public static async Task<DrainResult> DrainAsync(
        Func<CancellationToken, Task<long>> runBatch, long fullBatch, int maxBatches, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runBatch);
        ArgumentOutOfRangeException.ThrowIfLessThan(fullBatch, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatches, 1);

        var total = 0L;
        for (var batch = 1; batch <= maxBatches; batch++)
        {
            var handled = await runBatch(cancellationToken);
            Debug.Assert(handled >= 0, "A batch can't handle a negative number of rows.");
            total += handled;
            if (handled < fullBatch)
            {
                return new DrainResult(total, batch, Capped: false);
            }
        }

        return new DrainResult(total, maxBatches, Capped: true);
    }
}
