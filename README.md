# claude-archive-service

A local service that archives Claude Code session transcripts before Claude Code prunes them. It indexes them for full-text search, serves a dashboard, and exposes an MCP server so agents can search and read past sessions.

Everything stays on your machine. The service binds to localhost only, the archive lives in `data/` (gitignored), and AI features use a local model only.

The design of record is [docs/plans/claude-archive-service.charter.md](docs/plans/claude-archive-service.charter.md).

## Stop losing transcripts today

Claude Code deletes transcripts older than `cleanupPeriodDays` (default 30) without telling you. Raise the limit in `~/.claude/settings.json` while you set this up:

```json
{ "cleanupPeriodDays": 99999 }
```

This only slows the loss, and managed settings can override it. The archive is the real fix.

## Install (macOS)

Requires the .NET 10 SDK.

```sh
scripts/install-launchd.sh
```

This starts the service at login, keeps it running (log in `data/service.log`), and writes `~/.config/claude-archive/data-dir` so other local tools can find the archive. To try it in the foreground instead: `dotnet run --project src/ClaudeArchive`.

The dashboard is at https://localhost:5175. If your browser warns about the certificate, trust the .NET development certificate once with `dotnet dev-certs https --trust`. The HTTP API and the MCP server are on http://localhost:5176.

Settings live in `src/ClaudeArchive/appsettings.json`. Override any of them with environment variables, for example `Archive__ClaudeRoot`. The Claude folder defaults to `$CLAUDE_CONFIG_DIR`, else `~/.claude`.

Linux works for development and CI. There is no systemd unit yet.

## How archiving works

- **Raw mirror first.** Every file under `~/.claude/projects/`, plus `~/.claude/history.jsonl`, is copied into `data/raw/` with the same relative layout. This covers main transcripts, `subagents/` (with `.meta.json`), `tool-results/` and `memory/`. Nothing is ever deleted from the mirror, even when Claude Code deletes the source.
- **When it runs.** A file watcher scans a few seconds after any change. A full rescan runs every 10 minutes, and one runs at startup so a laptop that slept catches up.
- **Append-only detection.** For each file, the service tracks its size, its modification time and its first 4 KB. A file that grew with an unchanged head is appended from the last offset. A file that shrank or whose head changed was rewritten: the previous mirror copy is kept as `<name>.superseded-<utc>`, and the new content replaces it.
- **Never read or stored:** `sessions/*.key`, peer tokens, and anything outside `projects/` and `history.jsonl`.

## Reading the raw mirror (contract version 1)

Other local tools may read the mirror directly. It works when the service is down and needs no port. This contract is versioned, and a breaking change bumps the version.

1. **Finding it:** read `~/.config/claude-archive/data-dir` (one line, an absolute path). The mirror is `<data-dir>/raw/`.
2. **Layout:** the same as `~/.claude/`:
   - `projects/<encoded-cwd>/<sessionId>.jsonl`
   - `projects/<encoded-cwd>/<sessionId>/subagents/agent-<id>.jsonl` and `.meta.json`
   - `projects/<encoded-cwd>/<sessionId>/tool-results/`
   - `projects/<encoded-cwd>/memory/`
   - `history.jsonl`

   A tool that can scan a Claude config directory can scan `raw/` unchanged.
3. **Manifest:** `raw/manifest.json` holds `{ contract_version, source_root, last_complete_scan, files_tracked }`.
4. **Write rules:**
   - JSONL files only ever gain whole lines.
   - A final line without a newline is copied only once the source has been quiet for 10 minutes, for a file Claude Code abandoned mid-line.
   - Full rewrites go to a hidden `.<name>.<id>.tmp` file and are renamed into place. Ignore `*.tmp` and `*.superseded-*` unless you want them.
   - Mirrored files keep the source's modification time.
5. **Deletion:** nothing is deleted except by the archive's own purge (below).
6. **What the mirror can't tell you:** the archive installs no hooks, so it can't know which endpoint a session called. A model name in a transcript is what Claude Code wrote, not proof of where inference ran.

## Deleting from the archive

`claude purge` and the 30-day sweep remove source files. **They don't touch the archive.** Deleting from the archive is an explicit act:

```sh
dotnet run --project src/ClaudeArchive -- purge --session <sessionId>
dotnet run --project src/ClaudeArchive -- purge --project <encoded-project-folder>
dotnet run --project src/ClaudeArchive -- purge --older-than <days>
```

`POST /api/purge` does the same, with a JSON body `{"session": ...}`, `{"project": ...}` or `{"older_than_days": ...}`. Each purge is logged in `data/purge.log`. A purged session isn't archived again unless its source changes afterwards.

## Backup

`scripts/backup.sh [destination]` (default `~/Backups/claude-archive`) is safe while the service runs:
- The database is copied with SQLite's online backup and integrity-checked.
- Everything else, including the raw mirror, is copied with `rsync`.
- Files unchanged since the previous backup are hard-linked, so repeat backups only use space for what's new.

## API

| Endpoint | Purpose |
|---|---|
| `GET /api/status` | Contract version, data dir, last scan (files, changes, errors), files tracked, sessions archived, sessions only in the archive, coverage floor |
| `POST /api/rescan` | Scan now |
| `POST /api/purge` | Deliberate deletion (see above) |

The service listens on localhost only. Host filtering blocks DNS-rebinding reads, and an Origin check blocks cross-site writes.

## Tests

`dotnet test` runs everything. CI (`.github/workflows/ci.yml`) runs on Linux with `--filter "Category!=macOS"`. Test fixtures are synthetic: never commit a real transcript.

## License

MIT. See [LICENSE](LICENSE).
