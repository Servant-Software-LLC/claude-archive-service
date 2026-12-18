# claude-archive-service: agent instructions

Start with `README.md`, then the plan in `docs/plans/claude-archive-service-plan.md`.

## Ground rules

- **This repo is public.** Commit nothing employer-specific or machine-specific: no real paths, names, Slack workspaces, org IDs, hostnames or ports from someone's private setup. Make settings configurable instead.
- **Never commit a real transcript**, nor an excerpt of one. Test fixtures are synthetic JSONL written by hand from the record shapes in the plan. `data/` is gitignored and must stay that way.
- **No outbound network calls.** AI features use a local model on `127.0.0.1` only, and text is redacted before it reaches the model.
- **Never read, store or log credentials** from `~/.claude`: `sessions/*.key`, `peerToken`, `messagingSocketPath`, `session-owner` and `api-request-route` records.
- **No consumer-specific code.** Other tools may consume this service's HTTP API, MCP server or raw mirror. Anything they need goes into a documented, general contract, never into code written for one consumer.
- .NET projects target `net10.0`. Build and tests must pass before work is done: `dotnet build && dotnet test`.

## Design and review

- Plans live in `docs/plans/`. Commitments go in `docs/decisions/` as numbered files that say what was decided and why.
- A design of record is reviewed in Charter (the `charter` skill, then `/charter-drain`), never in a draft PR. A PR is for the code that follows.

## Git

Use `git -C <repo-root> <command>`. Never `cd <path> && git ...`.
