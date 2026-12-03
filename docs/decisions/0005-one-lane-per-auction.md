# 0005. One lane per auction in front of the engine's shared connection pool

- **Status:** PROPOSED, awaiting Joey Schnepel's approval

## Context

Every engine command takes a connection from one shared pool (50 connections by default) and then waits, up to the lock timeout, for its auction's row lock. Commands on one auction can only run one at a time on that lock. When many bidders pile onto one auction, each waiting command still holds a pooled connection while it waits. Enough of them use up the pool, and a bid on a quiet auction then waits for a connection, though nothing is locking its row.

The goal is isolation: what happens on one auction shouldn't slow bidding on another.

## Decision

- The engine keeps one in-memory lane per auction, in front of the shared pool (`AuctionLanes`). A command waits in its auction's lane and takes a connection only when the command ahead of it has finished, so a busy auction holds one connection at most.
- A lane holds the running command and at most `LaneQueueLimit` waiting ones (100). The next command, or one that waits longer than `LaneWaitTimeout` (10 s, a backstop: behind the API, its 5 s deadline on every engine call ends a long wait first), gets `Busy` at once, without touching the database. That is the same retryable outcome as a lock timeout: the API answers 503 with Retry-After, and nothing is recorded under the idempotency key.
- A lane exists only while a command for its auction is in flight, so memory is bounded by the commands in flight.
- The row lock still decides correctness. A lane only orders who asks for the lock next, so the close worker, a second engine instance, or a lock held from outside are all still safe.

## Alternatives considered

- **A connection pool per auction:** rejected. It doesn't make one auction faster, because its commands still run one at a time on the row lock, and about 40 live auctions plus visitors' listings, each holding its own connections, would exceed PostgreSQL's connection limit.
- **A bigger shared pool:** rejected. It only moves the point where one auction starves the rest, and uses more database connections.
- **A shorter lock timeout:** rejected. It turns bidders on a busy auction away sooner, but a waiting command still holds a connection for that long.

## Consequences

- With 50 simulated bidders on one auction, 49 wait in memory instead of in PostgreSQL, and bids elsewhere are unaffected (REL-01, `AuctionLaneTests`).
- Lanes are per engine instance. With two instances, one busy auction holds at most one connection on each.
- Waiting in a lane counts toward the API's 5 s deadline on every engine call, like waiting for the lock did before.
