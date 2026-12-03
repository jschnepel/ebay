namespace Auction.IntegrationTests.Infrastructure;

/// <summary>
/// Bounded waiting for the tests (ADR-0007 rule 2): polling a fixed number of times, paging up to a fixed
/// number of pages, and finding the repository root within a fixed depth.
/// </summary>
internal static class Poll
{
    /// <summary>The most pages a test follows a cursor through; a test host's lists never come close.</summary>
    public const int MaxPages = 100;

    private const int MaxDepth = 12;

    /// <summary>
    /// Reads until <paramref name="done"/> holds, at most <paramref name="attempts"/> times with
    /// <paramref name="interval"/> between reads; fails the test, naming <paramref name="what"/> and the last
    /// value read, if it never does.
    /// </summary>
    public static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> done, int attempts, TimeSpan interval, string what)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(done);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);

        var last = default(T);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            last = await read();
            if (done(last))
            {
                return last;
            }

            if (attempt < attempts)
            {
                await Task.Delay(interval, TestContext.Current.CancellationToken);
            }
        }

        Assert.Fail($"Timed out waiting for {what} after {attempts} tries; last read: {last}");
        throw new InvalidOperationException("Assert.Fail always throws.");
    }

    /// <summary>How many reads <paramref name="interval"/> apart fit in <paramref name="within"/>, plus the first.</summary>
    public static int AttemptsWithin(TimeSpan within, TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(within, TimeSpan.Zero);
        return 1 + (int)Math.Ceiling(within / interval);
    }

    /// <summary>The directory holding <c>Auction.slnx</c>, found by walking up from the test output.</summary>
    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < MaxDepth && directory is not null; depth++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Auction.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Auction.slnx not found within {MaxDepth} directories of the test output.");
    }
}
