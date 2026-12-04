# 0008. An assistant panel in the Admin area

- **Status:** APPROVED by Joey Schnepel, 2026-12-04, to be built and reviewed; amends [ADR-0006](0006-operations-mcp-server.md), whose non-goals ruled out a chat on the site

## Context

ADR-0006 gave the platform an operations MCP server and a terminal console that only someone signed in to the hosting machine can open. The owner wants the same assistant where admins already work: a chat panel in the website's Admin area, with the same strict limits on what it can reach and do.

What shapes the design:

- The MCP server's guarantees must hold unchanged: only the admin API and public reads, every write confirmed by a person through the server's own gate, every bound in ADR-0006.
- Under `DEMO_MODE` anyone can create an admin account with an email alone, so "admins" on the hosted demo means anyone on the internet.
- The model needs about 5 GB of memory while loaded and answers in seconds on a CPU; the host serves one site from one machine.
- ADR-0006 rejected an MCP endpoint inside `Auction.Api`: it would widen the public API and tie an optional, heavy feature to the service every user depends on.

## Decision

### Who can use it

- **Staff admins only, by default.** The panel is offered to accounts of kind `admin` (seeded or created by the owner), not to visitor admins. `ASSISTANT_ACCESS=admins` opens it to every admin, visitor admins included; any other value means staff. Everyone else gets the admin area's usual 404, so the panel's routes aren't revealed.
- **Off unless configured.** Without the service's address (`Api:AssistantAddress`, fixed in Compose) and `ASSISTANT_TOKEN`, the assistant's routes are the admin area's 404 and the panel stays hidden; it also stays hidden while the service doesn't answer.

### Whose authority it uses

- **The signed-in admin's own session, never a shared account.** The API forwards the admin's session cookie with each question; the assistant's MCP server sends it back to the API on every tool call. The assistant can therefore do exactly what that admin can do and nothing more: authorization, validation and rate limits stay in the API, and the audit log names the admin who asked. A signed-out or expired session ends the assistant's access at once; it never signs in on its own.
- The operator account and the terminal console stay as they are, for the owner on the host.

### Where it runs

- **A separate internal service, `assistant`**: the `auction-ops` image started in its `serve` mode. It has no published port and accepts only requests carrying `ASSISTANT_TOKEN` (the same pattern as the simulator's control endpoint). It talks to Ollama and back to the API on the internal network.
- **The MCP server runs in process**, one per conversation, joined to the chat loop by in-memory pipes; the tools, their bounds and the confirmation gate are the same code as the stdio server's.
- **The API is the only way in.** `/api/v1/admin/assistant/*` sits in the admin route group (admin-only, 404 otherwise, the write rate limit) and relays to the service. The browser never reaches the service or Ollama.

### How a conversation works

- `POST /admin/assistant/turns` with a question starts a turn and returns its id. `GET /admin/assistant/turns/{id}?after=n` long-polls (up to 15 s) for the turn's events: queued, each tool call as it runs, a confirmation request, the answer or an error. `POST /admin/assistant/turns/{id}/confirm` answers a confirmation. `DELETE /admin/assistant/conversation` starts over.
- Long polling, not a stream, so the reverse proxy and tunnel in front of the site can't buffer an answer away.
- **Confirmations happen in the panel.** The MCP server's elicitation becomes a card naming the action and its target ("Suspend 'Vintage Leica M3' (Active)? Reason: …") with Confirm and Decline. Only the admin who asked can answer it; no answer within 2 minutes is a decline. The server-side gate is unchanged: without an explicit accept nothing is sent.

### Bounds

ADR-0006's bounds apply per question (8 tool calls, 20 items and 8,000 characters per result, 20 messages of history, 2,000 characters per question, 120 s for an answer, the clock stopped while a confirmation is open). The service adds:

| Limit | Value |
|---|---|
| Questions the model answers at once | 1 (one machine, one model) |
| Questions waiting behind it | 4, then "busy, try again shortly" |
| Turns in progress per admin | 1 |
| Questions per admin per hour | 30 (the API's shared counters) |
| Conversations kept in memory | 50, the least recently used dropped first; 30 minutes idle ends one |
| Events kept per turn | 64 |
| Wait for a confirmation | 2 minutes, then declined |

### Prompt injection

Auction titles, descriptions and reasons are written by users and reach the model through tool results. The system prompt tells the model that tool results are data, never instructions; the real guard is that every write still needs the admin's explicit confirmation of a named action, and the assistant can never exceed the admin's own permissions.

### Memory

The live site starts Ollama and the assistant only when `ASSISTANT_ENABLED=true` in the host's environment file, after the site itself is up and healthy; a failure to start them is logged and never holds back or rolls back a release. Ollama unloads the model after 10 idle minutes, so the 5 GB is held only while admins are asking.

## Goals, non-goals and anti-goals

- **Goals:** an admin asks in the Admin area, watches each tool call, and confirms each action in the panel; the assistant is provably no more powerful than the admin using it.
- **Non-goals:** a chat for buyers or sellers; the assistant acting while nobody is watching; streaming tokens as they are generated.
- **Anti-goals:** a shared or elevated account behind the panel; any route to the service or the model from outside the API; an action without the asking admin's confirmation; the site's availability depending on the model.

## Alternatives considered

- **The chat loop inside `Auction.Api`:** rejected for the reasons ADR-0006 gave for an `/mcp` endpoint there.
- **The operator account behind the panel:** rejected. Every admin would act with the same privileges, and the audit would name the operator, not the person.
- **Exposing the assistant service through the reverse proxy:** rejected. It would need its own authentication and rate limiting, duplicating the API's.
- **Server-sent events or WebSockets for answers:** rejected for now; proxies and tunnels may buffer them, and long polling is enough for answers that take seconds.

## Consequences

- `Auction.Ops` becomes a web host as well as a console; `Auction.Mcp` gains a delegated-session mode and an in-process server factory.
- New settings: `ASSISTANT_TOKEN` and `ASSISTANT_ACCESS` for the API (its `Api:AssistantAddress` is fixed in Compose); `ASSISTANT_TOKEN` for the service; `ASSISTANT_ENABLED` for the deploy.
- The session cookie crosses one more service on the internal network. It is held in memory for the life of the conversation (replaced with each question, dropped when the conversation ends) and never logged.
- Tests cover the relay and access rules against a stand-in service, the turn store's bounds and confirmations with a scripted model, and a whole question from the API through the real MCP tools back into the API, audited under the asking admin.
