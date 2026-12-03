using System.Text.Json.Serialization;
using Auction.Domain;

namespace Auction.Engine;

/// <summary>Why a command was refused. <see cref="None"/> means it succeeded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CommandError>))]
public enum CommandError
{
    None,

    /// <summary>The idempotency key is empty or longer than 255 characters.</summary>
    InvalidKey,

    /// <summary>The key was already used by this actor for a different request.</summary>
    KeyReused,

    /// <summary>The auction stayed locked past the lock timeout. Nothing was recorded; safe to retry.</summary>
    Busy,

    NotFound,
    NotOwner,
    InvalidState,
    ValidationFailed,
    HasBids,
    AuctionNotActive,
    AuctionEnded,
    SelfBid,
    AboveCap,
    BelowMinimum,
    WrongIncrementAmount,
    MaximumLowered,

    /// <summary>The seller already has the most open drafts allowed.</summary>
    DraftLimit,

    /// <summary>The seller already published the most auctions allowed today (UTC, by the database clock).</summary>
    PublishLimit,

    /// <summary>The draft already has the most images allowed.</summary>
    ImageLimit,
}

/// <summary>
/// The result of a command. Stored under the idempotency key, accepted or rejected, and returned as-is
/// when the same request is repeated.
/// </summary>
public sealed record CommandOutcome
{
    public CommandError Error { get; init; }

    public AuctionId? AuctionId { get; init; }

    /// <summary>The auction's version after the command.</summary>
    public long? Version { get; init; }

    /// <summary>For an accepted bid: its place in the order of accepted bids (1, 2, 3, …).</summary>
    public long? BidSequence { get; init; }

    public UserId? LeaderId { get; init; }

    public Money? CurrentPrice { get; init; }

    public IReadOnlyList<FieldError> FieldErrors { get; init; } = [];

    /// <summary>True when this outcome was recorded by an earlier request with the same key.</summary>
    [JsonIgnore]
    public bool Replayed { get; init; }

    [JsonIgnore]
    public bool Succeeded => Error == CommandError.None;
}

/// <summary>Who is acting, and the idempotency key their client sent.</summary>
public sealed record CommandContext(UserId Actor, string IdempotencyKey);

public sealed record EngineOptions
{
    public AuctionLimits Limits { get; init; } = AuctionLimits.Default;

    /// <summary>How long a command waits for the auction lock before it gives up with <see cref="CommandError.Busy"/>.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Attempts per command when a lock times out or a deadlock is detected.</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>
    /// Commands that may wait in an auction's lane behind the one running; the next gets <see cref="CommandError.Busy"/>
    /// at once. Above the 50 simulated bidders, so a hot burst queues instead of being turned away.
    /// </summary>
    public int LaneQueueLimit { get; init; } = 100;

    /// <summary>
    /// How long a command waits in its auction's lane before it gives up with <see cref="CommandError.Busy"/>. A
    /// backstop: behind the API, its 5 s deadline on every engine call ends a long wait first.
    /// </summary>
    public TimeSpan LaneWaitTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the close worker looks for auctions due to start or end.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The most auctions one sweep advances before the worker checks again at once.</summary>
    public int SweepBatchSize { get; init; } = 100;

    /// <summary>How long a command's idempotency record is kept; a key older than this is new again.</summary>
    public TimeSpan KeyRetention { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How often the close worker deletes idempotency records past <see cref="KeyRetention"/>.</summary>
    public TimeSpan KeySweepInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Idempotency records deleted per batch; a key-sweep pass runs at most 100 batches.</summary>
    public int KeySweepBatchSize { get; init; } = 1_000;

    /// <summary>Open drafts per seller (UI-05).</summary>
    public int MaxOpenDrafts { get; init; } = 10;

    /// <summary>Auctions one seller may publish per UTC day (UI-05).</summary>
    public int MaxPublishesPerDay { get; init; } = 20;

    /// <summary>Images per auction (UI-05).</summary>
    public int MaxImages { get; init; } = 4;

    /// <summary>False runs the commands without the close worker (one instance must have it on).</summary>
    public bool CloseWorkerEnabled { get; init; } = true;

    /// <summary>Checked at startup, so a bad setting stops the service instead of failing later.</summary>
    public bool IsValid() =>
        LockTimeout > TimeSpan.Zero
        && MaxAttempts >= 1
        && LaneQueueLimit >= 0
        && LaneWaitTimeout > TimeSpan.Zero
        && SweepInterval > TimeSpan.Zero
        && SweepBatchSize >= 1
        && KeySweepBatchSize >= 1
        && KeyRetention > TimeSpan.Zero
        && KeySweepInterval > TimeSpan.Zero
        && MaxOpenDrafts >= 1
        && MaxPublishesPerDay >= 1
        && MaxImages >= 1
        && Limits.AmountCapCents is >= 1 and <= 1_000_000_000
        && Limits.MinDuration > TimeSpan.Zero
        && Limits.MaxDuration >= Limits.MinDuration;
}
