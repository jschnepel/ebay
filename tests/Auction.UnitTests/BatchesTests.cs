using Auction.Domain;

namespace Auction.UnitTests;

/// <summary>A drain pass runs batches until one comes back short, and never more than its cap (ADR-0007 rule 2).</summary>
public sealed class BatchesTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_pass_stops_at_the_first_short_batch()
    {
        var sizes = new Queue<long>([10, 10, 3, 10]);

        var result = await Batches.DrainAsync(_ => Task.FromResult(sizes.Dequeue()), fullBatch: 10, maxBatches: 100, _ct);

        Assert.Equal(new DrainResult(Total: 23, Batches: 3, Capped: false), result);
        Assert.Single(sizes);
    }

    [Fact]
    public async Task A_backlog_larger_than_one_pass_stops_at_the_cap_and_says_so()
    {
        var calls = 0;

        var result = await Batches.DrainAsync(
            _ =>
            {
                calls++;
                return Task.FromResult(10L);
            },
            fullBatch: 10,
            maxBatches: 4,
            _ct);

        Assert.Equal(new DrainResult(Total: 40, Batches: 4, Capped: true), result);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task An_empty_first_batch_ends_the_pass()
    {
        var result = await Batches.DrainAsync(_ => Task.FromResult(0L), fullBatch: 10, maxBatches: 4, _ct);

        Assert.Equal(new DrainResult(Total: 0, Batches: 1, Capped: false), result);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(10, 0)]
    public async Task A_pass_needs_a_positive_batch_size_and_cap(long fullBatch, int maxBatches)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Batches.DrainAsync(_ => Task.FromResult(1L), fullBatch, maxBatches, _ct));
    }
}
