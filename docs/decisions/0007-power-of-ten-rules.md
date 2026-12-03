# 0007. NASA's Power of 10 rules, adapted for .NET

- **Status:** APPROVED by Joey Schnepel, 2026-12-03

## Context

Gerard Holzmann's "Power of 10" rules (NASA/JPL, 2006) are ten coding rules for safety-critical C. Each is simple enough to check mechanically, and together they make code easier to analyse and review. The project adopts them as its coding rules, kept as close to the originals as C# on a managed runtime allows. Four rules need adapting because C# has no preprocessor macros, manages memory for the program, and gets its pointers from the runtime.

The existing engineering rules ([architecture.md](../architecture.md#engineering-rules)) already cover some of this: warnings as errors, method size, nesting and complexity limits.

## Decision

| # | Original rule | As adopted here | Checked by |
|---|---|---|---|
| 1 | Simple control flow: no `goto`, `setjmp`/`longjmp` or recursion | No `goto` and no recursion, direct or indirect. Exceptions only for failures, never for normal control flow | Source-scan test (`goto`); review (recursion) |
| 2 | Every loop has a fixed upper bound | Every loop's bound is visible in the code: a `for`/`foreach` over a bounded collection, or a count checked against a named constant (pages, retries, attempts, rounds). No `while (true)` or `for (;;)`. **Exception:** a loop that runs for the life of a process (a hosted service, the operator console's chat loop) is bounded by its `CancellationToken`, and each pass does bounded work | Source-scan test; review |
| 3 | No dynamic memory allocation after initialisation | **Adapted** (the runtime allocates): every allocation is bounded. Each collection, buffer, request, response, cache and history has a stated maximum, and nothing grows with input or time without a limit | Review; tests at each limit |
| 4 | A function fits on one page (about 60 lines) | Unchanged: a method is at most 60 logical lines | Review (already an engineering rule) |
| 5 | At least two assertions per function | **Adapted:** every non-trivial method (more than one expression) makes at least two checks: guard clauses on its inputs (`ArgumentNullException.ThrowIfNull`, `ArgumentOutOfRangeException.ThrowIf…`), and a check of its invariants or results (`Debug.Assert` for states that can't happen, an explicit check that returns an error for ones that can). Checks have no side effects, and a failed check is handled explicitly | Review |
| 6 | Declare data at the smallest possible scope | Unchanged in spirit: locals declared where used; `private`, `sealed`, `readonly`, `init` and records by default; no mutable static state | Analyzers (CA1051, CA1852, IDE0044); review |
| 7 | Check every non-void return value, and validate parameters | No ignored results: a discarded value is an explicit `_ =` with a comment saying why; every HTTP status is checked; nullable warnings are errors. Parameters are validated as in rule 5 | Analyzers (CA1806, VSTHRD110, nullable); review |
| 8 | Limit the preprocessor to includes and simple macros | **Adapted** (no macros in C#): no `#if` or `#define`; no `dynamic`, `Reflection.Emit` or runtime code generation. Attributes and source generators only where a framework requires them (EF Core, gRPC, logging, the MCP SDK) | Source-scan test |
| 9 | Restrict pointers: one level of dereference, no function pointers | **Adapted** (the runtime manages references): no `unsafe` code and no pointers. Delegates only where an API takes a callback (framework registration, a narrow `Func` parameter), and never stored in mutable state | Source-scan test (`unsafe`); review |
| 10 | Compile with every warning on from day one, and analyse daily | Unchanged in substance: warnings as errors at `latest-recommended`, Sonar and the threading analyzers, on every build and in CI. No `#pragma warning disable` or `[SuppressMessage]` without a one-line justification beside it | Build; source-scan test |

- **Scope:** all code under `src/` and `tests/`. In tests, rule 5 is met by the test's own assertions, and test data may be unbounded only when it's a literal in the test.
- **Existing code** is brought into line in its own change, not mixed with feature work, and before any new feature work, so the scan runs across the whole repo from the start. A scan when this was proposed found six `while (true)` loops (two in `src/`, four in `tests/`). A review against rule 2 found about twenty more without a visible bound: drain loops that ran until caught up, a compare-and-swap retry, three database reads with no `LIMIT`, and paging, polling and directory walks in the tests. Each was bounded in practice by an attempt count, a deadline or the data, but not visibly in the loop. Assertions were well below rule 5's density. No `goto`, `#if`, `dynamic` or `unsafe` code. Rule 5's density in existing code is raised as each method is next changed, since no scan checks it.
- **Enforcement:** one test (`CodeRulesTests`) scans the source for what text alone can show (`goto`, `while (true)`, `for (;;)`, `unsafe`, `dynamic`, `#if`, `#define`, an unjustified suppression). The analyzers already enforce rules 6, 7 and 10. The rest is checked in review, against this table.

## Alternatives considered

- **Adopt the rules verbatim:** rejected. Rule 3 would forbid `new` after start-up, which a managed runtime can't honour, and rules 8 and 9 talk about C features C# doesn't have. Rewording them to their intent keeps the discipline without rules nobody could follow.
- **Write a Roslyn analyzer for every rule:** deferred. A source scan and the existing analyzers cover most rules cheaply; a custom analyzer for recursion and assertion density can follow if review misses them.

## Consequences

- The engineering rules in [architecture.md](../architecture.md#engineering-rules) gain this table once approved.
- More guard clauses and assertions, and named bounds for every loop and collection, in every method. Code gets slightly longer and much more explicit about its limits.
- The clean-up of existing code is a separate piece of work.
