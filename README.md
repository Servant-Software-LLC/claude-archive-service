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

### On a new machine

1. Install the .NET 10 SDK, clone this repo, and run `scripts/install-launchd.sh`. The service now starts at every login and restarts if it stops.
2. Trust the development certificate once: `dotnet dev-certs https --trust`. Then open https://localhost:5175.
3. Let Claude Code use it: register the MCP server and copy the skill ([below](#use-it-from-claude-code-mcp)).
4. Optional, for summaries and Insights: create `src/ClaudeArchive/appsettings.Local.json` (git ignores it) naming a local model ([Local AI](#local-ai-optional)), for example:
   ```json
   { "Llm": { "ServerPath": "/path/to/llama.cpp/build/bin/llama-server", "ModelPath": "/path/to/model.gguf" } }
   ```
   Then restart the service (below). Everything else works without it.
5. Optional: install [herdr](https://herdr.dev) for live sessions and **Open in herdr**, and set `Herdr:TerminalApp` (for example `Ghostty`) in the same file to bring your terminal forward.

After a `git pull` or a settings change, restart it; it rebuilds as it starts: `launchctl kickstart -k gui/$(id -u)/local.claude-archive`. Status on the dashboard shows whether the scan, the index, herdr and the local model are healthy.

The dashboard is at https://localhost:5175. If your browser warns about the certificate, trust the .NET development certificate once with `dotnet dev-certs https --trust`. The HTTP API and the MCP server are on http://localhost:5176.

Settings live in `src/ClaudeArchive/appsettings.json`. Put this machine's own values (model paths, a local server's URL) in `src/ClaudeArchive/appsettings.Local.json`, which git ignores. Environment variables override both, for example `Archive__ClaudeRoot`. The Claude folder defaults to `$CLAUDE_CONFIG_DIR`, else `~/.claude`.

Linux works for development and CI. There is no systemd unit yet.

## How archiving works

- **Raw mirror first.** Every file under `~/.claude/projects/`, plus `~/.claude/history.jsonl`, is copied into `data/raw/` with the same relative layout. This covers main transcripts, `subagents/` (with `.meta.json`), `tool-results/` and `memory/`. Nothing is ever deleted from the mirror, even when Claude Code deletes the source.
- **When it runs.** A file watcher scans a few seconds after any change. A full rescan runs every 10 minutes, and one runs at startup so a laptop that slept catches up.
- **Append-only detection.** For each file, the service tracks its size, its modification time and its first 4 KB. A file that grew with an unchanged head is appended from the last offset. A file that shrank or whose head changed was rewritten: the previous mirror copy is kept as `<name>.superseded-<utc>`, and the new content replaces it.
- **Never read or stored:** `sessions/*.key`, peer tokens, and anything outside `projects/` and `history.jsonl`.

## The dashboard

Open https://localhost:5175 (or http://localhost:5176, which needs no certificate).

- **Recent** (the landing page): every session's latest turns in one stream, newest first. A turn is a prompt you typed and Claude's final text reply, with the tool calls in between folded into a count. New turns arrive live over server-sent events; when you have scrolled down, a "N new" pill waits instead of moving the page. Filter by project, period (today, 24 h, 7 d), live sessions, or text, and switch to **latest per session** for a one-card-per-session overview of what every session is doing. A turn is *no reply yet* while Claude is still working and *interrupted* when the next prompt came before a reply. Subagents are hidden unless you ask for them, and so are headless runs (see below).
- **Digest**: what changed since you last looked. **Sessions awaiting a reply** (an `AskUserQuestion` Claude asked that nobody answered, a task list left unfinished, a herdr pane reporting `blocked`), oldest first; **possible open loops** found since; **saved searches** with their new-match counts (save one from Search); **activity** per project; and transcripts Claude Code will delete within three days. The Digest is pull-only: the archive sends no notifications. Reading it moves nothing; **mark all seen** moves the marker (until then it covers the last 7 days).
- **Insights**: the week in review, written by a local model from session summaries: themes, decisions across sessions and the most interesting findings, each linked to its sessions, plus every open loop grouped by project. Rebuilt daily or with **Refresh**. Without a model it says why, and the heuristic open loops still show.
- **Find source** (in Search): paste text copied from a terminal or Slack to find the message it came from. Markdown markers, backticks, link targets, smart quotes, bullets and line wrapping are ignored: both sides are normalised, the paste is cut into a few distinctive eight-word windows, each is looked up in a trigram index, and messages are ranked by how many windows they contain. The original reply ranks above later prompts that quoted it.
- **Search**: full-text search with filters (project, role, kind, dates, tools, thinking, meta, subagents), highlighted matches, and deep links (`/?view=search&q=...`). Only prompts, replies and compaction summaries show at first: turn on **tools** (`tools=true` in the link), or pick `tool_use` or `tool_result` as the kind, to search tool calls and their results; saved searches leave them out unless saved with one of those kinds. Subagents are left out unless you turn them on (`subagents=true` in the link); saved searches count top-level sessions only. Headless runs are left out too, unless you turn on **headless**.
- **Sessions**: projects (most recently active first, with a filter box that matches the name or folder as you type; Enter opens the first match), their sessions (with each one's one-line summary), and the transcript, headed by its local-AI summary (outcome, decisions, open loops, artifacts) and a **Summarise** button: rendered markdown, one collapsible line per tool call with its result, collapsed thinking, compaction boundaries, subagent runs nested under the call that started them, and a copy-ref and copy-text button on every message. Only prompts and replies show at first: the **tools**, **thinking** and **meta** toggles add the rest, and the browser remembers them. Replies left side by side by hidden records share one header. A ref to a hidden record still shows it. Opening a ref (`/s/<session>/<uuid>`) in a browser lands on that message.

**Headless runs** are sessions nobody sat at: `claude -p` and the SDK (entrypoint `sdk-cli`), and sessions in temporary folders (`/tmp`, `/var/folders` and the system temp folder), which is where agents and test harnesses start them. Recent, Search and Sessions hide them, and projects that hold nothing else, unless you turn on **headless** (`headless=1` in the link); open loops never come from them. They stay archived, searchable through the API and MCP, and a ref to one still opens it. Settings: `Headless:Entrypoints` (default `["sdk-cli"]`; a list here replaces the default) and `Headless:Folders` (folders to add to the temporary ones, such as a benchmark's run folder).
- **Live**: every [herdr](https://herdr.dev) pane running Claude, with its workspace, tab, status (idle, working, blocked, done) and session, and a **Focus pane** button.
- **Stats**: sessions and tokens per day as simple bar charts (hover for the numbers, or open the table), and sessions, subagents and tokens per project and per model. Subagents are counted: their tokens are real usage.
- **Status**: scans, mirror size, sessions that exist only in the archive, the coverage floor, index lag, parse errors, unknown record types and Claude Code versions.

### Open loops

An open loop is something a session left unfinished. They are found from each session's final turn, without a model, and they are leads, not facts, so the page and the MCP tools say "possible". Strongest first:

| Kind | When |
|---|---|
| `unanswered_question` | Claude called `AskUserQuestion` and no answer came back |
| `todo` | the last task list (`TaskCreate`/`TaskUpdate`, or `TodoWrite`) still has incomplete items |
| `interrupted` | a prompt with no reply, or a tool call with no result, and the session idle for 30 minutes and not open anywhere |
| `question` | Claude's final reply ends with a question (shown in Insights, not the Digest) |
| `offer` | Claude's final reply ends with an offer: "Want me to…", "Should I…", "Shall I…" (shown in Insights, not the Digest) |

The local model adds its own loops from each session's summary (`todo`, `follow_up`, `question`, `blocked`), catching things the heuristics can't, such as "agreed to revisit the retry policy after the load test". A loop you dismissed is not re-created when the summary is regenerated.

A new prompt in the session resolves its earlier loops: it proves you replied, not that the work was done, so nothing is ever marked done. You can mark a loop **resolved** or **dismiss** it. Sessions that are noise raise none: headless runs (see **Headless runs** above), subagents, and sessions in which Claude never replied. Setting: `OpenLoops:IdleMinutes` (30).

### Local AI (optional)

Session summaries and Insights use a model on this machine, never a hosted API, and text is redacted before it reaches the model. Any OpenAI-compatible server works, tried in this order:

- **First, a model Darkbloom already has loaded**, so the archive doesn't load a second copy of a model that is already in memory. It reads Darkbloom's files at each use: `~/.darkbloom/local.json` for the address and key (the key is never logged or stored), and `loaded-models.json` for what is loaded. `/v1/models` also lists models that aren't loaded, and asking for one can make Darkbloom unload another. The best loaded model is chosen by `Llm:Darkbloom:Prefer`, a list matched against parts of names (by default `qwen4-35b`, `qwen3.8-27b`, `qwen3.6-35b`, `gpt-oss`). Loaded models that the list doesn't name aren't used. When a model is busy (429), the next loaded one is tried, then the servers below. Darkbloom is used only when its `[local]` route in `~/.config/darkbloom/provider.toml` is one of `Llm:Darkbloom:Routes` (default `this-mac`), because other routes can pass requests to other machines. Status shows the models it would try, or why Darkbloom was skipped. Settings: `Llm:Darkbloom:Enabled` (true), `Dir`, `ProviderConfig`, `ContextTokens` (32768).
- **A server you already run** (`Llm:Url`, `Llm:Model`, `Llm:ApiKey`). It is used only after its `/v1/models` lists `Llm:Model`, because a port answering proves nothing about which model answers.
- **Otherwise, the archive's own llama.cpp** (`Llm:ServerPath`, the `llama-server` binary, and `Llm:ModelPath`, a GGUF file). It starts on demand on `127.0.0.1:8093` (`Llm:Port`) with a random key for each start, and stops after 10 minutes without a request (`Llm:IdleMinutes`). Checking whether a model is available doesn't count as a request, and the summary pass checks only when sessions are waiting. After a failed start it waits 10 minutes before trying again, and Status shows llama.cpp's error.

Every URL, Darkbloom's included, must be loopback (`127.0.0.1`, `::1` or `localhost`); any other is refused. Output is constrained by a JSON schema, with JSON mode and validation as the fallback for servers that ignore it.

A session is summarised once it has been idle for 30 minutes (`Summaries:IdleMinutes`) and has changed since its last summary. The cache key is the last message summarised, so an unchanged session is never summarised twice. The model sees prompts, Claude's text and one line per tool call; never tool results or thinking. Claude Code's compaction summary stands in for the turns it covers, and an input over budget (about 60 % of the model's context) keeps the opening and the tail. Headless runs and temporary folders are skipped, as for open loops; **Summarise** in a session's header does any session on demand. Artifacts (files edited, PR links, ticket keys) are read from the transcript, and the model may only add to them.

### herdr (optional)

When `herdr` is found (`Herdr:Path`, else `PATH`, `~/.local/bin`, `/opt/homebrew/bin` or `/usr/local/bin`) the service polls `herdr pane list` every 15 seconds and maps each Claude pane to its session:

- through herdr's `agent_session`, when herdr's Claude integration reports one (`kind: "id"`, or `kind: "path"` to the transcript);
- otherwise through the pane's process id (`herdr pane process-info`) and Claude Code's `~/.claude/sessions/<pid>.json` marker.

Either way works, so the integration is optional. Sessions open in a pane get a badge with the tab name and status, and a **Focus pane** button. If a herdr call fails, or a Claude pane can't be matched to a session, Status says so (`herdr.error`, `herdr.unmapped_panes`).

Every other session has **Open in herdr**, which:

1. focuses the session's pane if it is already open;
2. refuses if a Claude Code process outside herdr has the session (resuming it twice would corrupt it);
3. refuses if the session's directory no longer exists, and shows the path;
4. puts a pruned transcript back into `~/.claude/projects/` from the archive: only files that are missing, never overwriting one, each logged to `data/restore.log`. This is the only time the service writes into `~/.claude`, and a restored, resumed session is new activity to any other tool that watches it;
5. reuses the tab already open for the session's folder, if one has a pane there with fewer than 4 panes in all (`Herdr:MaxPanesPerTab`), preferring the focused tab: it splits the tab's largest pane, to the right when the pane is wide and down when it is tall, so repeated splits don't make thin columns (`herdr pane split --direction --cwd --focus`). Otherwise, or if the split fails, it creates a tab in the session's directory, labelled with its folder name (`herdr tab create --cwd --label --focus`). Both stay in `Herdr:Workspace` if set, and `Herdr:ReuseTab: false` always creates a tab. Then it starts `claude --resume <session>` in the new pane (`herdr agent start`). A new pane's shell is busy with its startup files for a moment, and herdr only starts an agent at an idle prompt, so the start is retried while herdr reports `agent_pane_busy`, for up to `Herdr:ShellReadySeconds` (15);
6. brings `Herdr:TerminalApp` (for example `Ghostty`) to the front, if set.

Every value in those commands comes from the archive's database, never from the request, and each runs as an argument list, never through a shell. The endpoint is POST-only behind the Origin check. Without herdr (`Herdr:Enabled: false`, or not installed) the button is **Copy resume command**: `cd '<dir>' && claude --resume <session>`, after the same restore.

Keys: `/` focuses search; `j`/`k` move through cards, `Enter` opens one, `o` opens it in herdr (or focuses its pane), `c` copies its ref; `g` then `r`, `d`, `i`, `f`, `s`, `l`, `t` or `u` goes to Recent, Digest, Insights, Search, Sessions, Live, Stats or Status; `?` lists them all.

## Use it from Claude Code (MCP)

Register the MCP server once, at user scope, so every session can search past sessions:

```sh
claude mcp add --transport http --scope user claude-archive http://localhost:5176/mcp
```

Then install the skill, so that phrases like "which session did we discuss X in" route to it:

```sh
mkdir -p ~/.claude/skills && cp -R skills/claude-archive ~/.claude/skills/
```

| Tool | Purpose |
|---|---|
| `get_status` | Call first: freshness, coverage floor, sessions that exist only in the archive, errors |
| `search_messages` | Full-text search with the API's filters, plus `group_by_session` and `count_only` |
| `list_sessions` · `list_projects` | Browse by project, date, branch, title, or live |
| `read_session` | A session as markdown, paged; condensed by default (prompts, replies, one line per tool call) |
| `read_message` | One message by ref, with the records around it |
| `search_prompts` | The prompts you typed, from `history.jsonl` |
| `find_source` | Paste in, ranked `{session, message ref, confidence}` out |
| `get_session_summary` | A session's local-AI summary: outcome, decisions, open loops, artifacts, and whether it is stale. Never runs the model |
| `get_insights` | Themes, decisions and most-interesting items from the last week, each with session refs, and an open-loop count |
| `get_digest` | What changed since the last-seen marker (or a time you give): sessions awaiting a reply, open loops, saved searches with new matches, activity per project, transcripts about to be cleaned up. Read-only |
| `list_open_loops` | Possible open loops, strongest signal first, by status, project or kind |
| `locate_session` | Is a session open in herdr (workspace, tab, pane, status), running elsewhere, or closed (with the resume command)? Never launches anything |
| `recent_activity` | The newest turns across all sessions, or each session's latest: "what have my sessions been doing?" |



Refs in tool output use `Archive:BaseUrl` (`http://localhost:5176`), so agents can fetch them with curl without trusting the dashboard's development certificate.

## The index

After each scan, new lines in the mirror are parsed into SQLite (`data/archive.db`) with an FTS5 full-text index. The index is built from the mirror, never from the source, so it can always be rebuilt: `POST /api/reindex`, or `dotnet run --project src/ClaudeArchive -- reindex`.

- **What is indexed:** prompts, Claude's replies, thinking (hidden from results unless asked for), one line per tool call (`Bash: git status`), tool results (cut to 4 KB), compaction boundaries and summaries, and system notes (as meta). Subagent transcripts become sessions of their own, linked to their parent. Every prompt in `history.jsonl` is imported too, including prompts whose transcript was pruned before the archive existed.
- **What is not:** `api-request`, `api-request-route`, `session-owner` and `file-history-*` records. They stay in the raw mirror only.
- **Redaction.** Text is redacted before it is indexed: keys and tokens (AWS, GitHub, Anthropic, OpenAI, Slack, Google), JWTs, bearer tokens, PEM private keys, and passwords in connection strings, URLs and `password=` settings become `[REDACTED:<kind>]`. The raw mirror is a verbatim copy and is not redacted; `/raw/{session}` redacts on the way out.
- **Session summaries.** Title (custom title, then agent name, then Claude Code's AI title, then the first prompt), project, branch, Claude Code version, models, linked PRs, prompt and record counts, and tokens (counted once per API message, although Claude Code repeats usage on every content block).
- **Find source index.** Prompts and replies are also normalised into a trigram index (`messages_tri`). The normaliser is a SQLite function the service registers on its own connections, so the `sqlite3` command line can read the database but cannot add messages to it.
- **Schema drift.** Record types the parser does not know and lines it cannot parse are counted, never fatal, and reported by `/api/status` with the Claude Code version that wrote them.

## Search syntax

`q` is FTS5 syntax: words are ANDed (`docker compose`), `"exact phrase"`, `OR`, `NOT`, `prefix*`, `NEAR(a b, 5)`. A query that is not valid FTS5 (`C#`, `"unbalanced`, `foo-bar.`) is searched again as quoted literal words instead of failing. Stemming is on: `rotate` finds `rotating`.

## Refs

Every search hit carries a `ref`: `http://localhost:5176/s/<session>/<uuid>`. Fetched with curl or by an agent, a ref returns markdown: the session header and the message with 8 records either side, the target marked ►, and a ref on every message so a reader can keep going. `?n=20` widens the window and `?full=true` includes tool results and thinking. `/s/<session>` returns the whole session (condensed, paged with `?offset=&limit=`). A browser opening a ref gets the dashboard instead.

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
| `GET /api/status` | Contract version, data dir, last scan (files, changes, errors), files tracked, sessions archived, sessions only in the archive, coverage floor, index counts and lag, parse errors, unknown record types, Claude Code versions seen |
| `POST /api/rescan` | Scan now |
| `POST /api/purge` | Deliberate deletion (see above) |
| `POST /api/reindex` | Rebuild the index from the mirror |
| `GET /api/search` | Full-text search. `q`, `project`, `session`, `from`, `to` (`yyyy-MM-dd` or ISO), `role` (`user`, `assistant`, `system`), `kind` (`text`, `thinking`, `tool_use`, `tool_result`, `compact`, …), `branch`, `model`, `meta=true`, `thinking=true`, `tools=false` (leave tool calls and results out), `subagents=false`, `headless=false` (leave headless runs out), `live_only=true`, `sort=recent`, `limit`, `offset` |
| `GET /api/sessions` | Session summaries, newest first. `project`, `from`, `to`, `q` (title or first prompt), `kind` (`main`, `subagent`, `all`), `branch`, `live_only`, `headless=false`, `limit`, `offset`. `changed_since=<unix seconds>` returns sessions whose `updated_at` is later, oldest change first, for consumers that sync incrementally |
| `GET /api/session/{id}` | One session: summary, subagents, and messages (`offset`, `limit`, `condensed=true`, `at=<uuid>` to page around a message) |
| `GET /api/projects` | Projects with session counts and last activity. `headless=false` counts only sessions that aren't headless runs |
| `GET /api/prompts` | Typed prompts from `history.jsonl`. `q`, `project`, `limit` |
| `GET /s/{session}`, `GET /s/{session}/{uuid}` | Refs (see above) |
| `GET /raw/{session}` | The archived transcript as JSONL, redacted line by line |
| `POST /api/find-source` | `{"text": "...", "limit": 10}`: where a paste came from, with confidence and ref |
| `GET /api/digest?since=` | The Digest (default since: the last-seen marker, else 7 days) |
| `POST /api/digest/seen` | Mark all seen: moves the marker and every saved search to now |
| `GET /api/loops?status=&project=&kind=` | Open loops (`status`: open, resolved, dismissed or all) |
| `POST /api/loops/{id}` | `{"status": "resolved"}`, `"dismissed"` or `"open"` |
| `GET`, `POST /api/saved-searches` | List saved searches with new-match counts; save one (`{"q", "name", "project", "kind"}`) |
| `DELETE /api/saved-searches/{id}`, `POST /api/saved-searches/{id}/seen` | Delete one; mark one seen |
| `GET /api/summary/{id}` | A session's summary (404 when there is none, with the model's state) |
| `POST /api/summary/{id}` | Summarise a session now (422 with the reason when no model is available) |
| `GET /api/insights` | Themes, decisions, most interesting, every open loop, and the model's state |
| `POST /api/insights/refresh` | Rebuild Insights in the background (202) |
| `GET /api/stats?days=` | Sessions and tokens per day, per project and per model |
| `GET /api/live` | Claude panes in herdr and their sessions |
| `POST /api/session/{id}/focus` | Focus the session's herdr pane |
| `POST /api/session/{id}/open` | Open in herdr (see above), or restore and return the resume command without herdr |
| `GET /api/recent` | Turns, newest first. `q`, `project`, `since` (`today`, `24h`, `7d`, `6h`, or a date), `before` (paging), `live_only`, `subagents`, `headless=false`, `group=session`, `limit` |
| `GET /api/recent/stream` | Server-sent events: `event: turns` with the turns added or changed, filtered like `/api/recent` |
| `GET /api/turn/{id}/tools` | The tool calls made during a turn |

The service listens on localhost only. Host filtering blocks DNS-rebinding reads, and an Origin check blocks cross-site writes.

## Tests

`dotnet test` runs everything. CI (`.github/workflows/ci.yml`) runs on Linux with `--filter "Category!=macOS"`. Test fixtures are synthetic: never commit a real transcript.

## License

MIT. See [LICENSE](LICENSE).
