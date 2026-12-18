# claude-archive-service

A local service that archives Claude Code session transcripts before Claude Code prunes them, indexes them for full-text search, serves a dashboard, and exposes an MCP server so agents can search and read past sessions.

**Status: planning.** No code yet. The design is in [docs/plans/claude-archive-service-plan.md](docs/plans/claude-archive-service-plan.md).

## Stop losing transcripts today

Claude Code deletes transcripts older than `cleanupPeriodDays` (default 30) without telling you. Until this service runs, raise the limit in `~/.claude/settings.json`:

```json
{ "cleanupPeriodDays": 99999 }
```

This only slows the loss, and managed settings can override it. The archive is the real fix.

## Privacy

Everything stays on your machine. The service binds to localhost only, archived data lives in `data/` (gitignored), and the AI features use a local model only. Test fixtures are synthetic: never commit a real transcript.

## License

MIT. See [LICENSE](LICENSE).
