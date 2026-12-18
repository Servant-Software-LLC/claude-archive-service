---
charter-format-version: 1
---
# Plan: claude-archive-service

A local service that archives Claude Code session transcripts before Claude Code prunes them, indexes them for full-text search, serves a dashboard, and exposes an MCP server so AI agents are first-class consumers.

You are starting with no prior context. Everything you need is in this file. Facts marked **(verified)** were checked on the owner's machine on 2026-12-18. Treat everything else as design to confirm while building.

:::note
**Settled before this review (2026-12-18):** the repo is `Servant-Software-LLC/claude-archive-service`, public, under the MIT licence. It must be public so it can be used on an employer's machine. This revision also adds three things to the first draft. §5a is a published **consumer contract**, because another local tool, which is private, will read the raw mirror. There are **naming and boundary rules**, so the archive's heuristics are not mistaken for confirmed facts. And there are lessons from that tool's own transcript research. The open decisions are in §15.
:::

---

## 1. Problem

- The owner runs many Claude Code sessions at once, one herdr tab per repo, often with several panes per tab.
- They paste Claude answers into Slack. When someone asks a follow-up, they can't find which session or pane the answer came from.
- Claude Code deletes transcripts older than `cleanupPeriodDays`, which defaults to 30 days. **(verified)**: the oldest transcript on disk is exactly 30 days old, and no `cleanupPeriodDays` is set. History is being lost continuously.
- herdr (the terminal multiplexer) has no search across panes or tabs. **(verified)**

Goals, in priority order:

1. **Never lose a transcript again.** This is an archive, not a cache.
2. **"Where did I say X?"** Paste a fragment of a Claude answer and get back the session, the exact message, the project, and the herdr pane if it's still open.
3. **A thorough dashboard** for browsing and reading sessions. It includes a **Recent** feed of the latest prompts and responses across every session (§11a), a **Digest** of what changed since you last looked (§11b), and AI **Insights** with **Open loops** (§11c).
4. **An MCP server** so agents can search and read past sessions ("what did we decide about Y last month?").

Non-goals for v1: other agents (Codex, Cursor; #4), multi-machine sync (no `machine` column; §15), cloud hosting, editing transcripts. Cross-linking with the Slack archiver is a permanent non-goal: the tools stay independent (§15).

## 2. Ownership and portability

- **Repo:** on the owner's **personal** GitHub org. The tool must be general-purpose and contain nothing employer-specific: no hard-coded paths, names, Slack workspaces or org IDs. The repo is `Servant-Software-LLC/claude-archive-service`, public, MIT, cloned to `~/Dev/Servant-Software-LLC/claude-archive-service`. The solution and project are `ClaudeArchive` (namespace `ClaudeArchive`), the LaunchAgent label is `local.claude-archive`, and the dashboard title is "Claude Archive".
- **Data never leaves the machine.** Transcripts contain proprietary code, Slack content and possibly secrets. `data/` is gitignored, the service binds to localhost only, and test fixtures must be synthetic. Never copy real transcripts into the repo.
- macOS is the primary target. Keep Linux working too, so CI can run and the tool stays general-purpose. Windows is not required.

## 3. Reference implementation: copy its shape

The owner already built `slack-archive-service`, a sibling tool that archives Slack the same way. If this machine has a clone of it, **read its `README.md` and `CLAUDE.md` first** and mirror its conventions unless there's a reason not to. The owner likes that shape. Summary, in case you can't read it:

| Aspect | slack-archive-service | Do the same here |
|---|---|---|
| Stack | .NET 10 ASP.NET Core minimal API, one project, `Microsoft.Data.Sqlite`, `ModelContextProtocol.AspNetCore` | Yes |
| Storage | `data/archive.db` (SQLite + FTS5) is the source of truth; `data/md/...` regenerated for grepping | Yes, plus a verbatim raw mirror (see §5) |
| Files | Flat: `Sync.cs`, `Db.cs`, `Mcp.cs`, `Markdown.cs`, `Program.cs`, `wwwroot/index.html` (single-file dashboard, no JS build step) | Yes |
| Ports | HTTPS 5173 dashboard, HTTP 5174 MCP | Use **5175 (HTTPS dashboard) / 5176 (HTTP MCP)** so both services can run side by side (§15 `service-ports`) |
| Message refs | `https://localhost:5173/m/<channel>/<ts>`: a browser opens the dashboard there; `curl` gets markdown with context | Yes: `/s/<sessionId>/<uuid>` |
| Run at login | `scripts/install-launchd.sh` (LaunchAgent, KeepAlive, log in `data/service.log`) | Yes |
| Backup | `scripts/backup.sh`: SQLite online backup + integrity check, rsync with hard links, timestamped folders | Yes |
| Agent skill | `skills/slack-archive/SKILL.md`, copied to `~/.claude/skills/` | Yes: `skills/claude-archive/SKILL.md` |
| Local AI | `Llm.cs`: an OpenAI-compatible client for llama.cpp. It uses an already-running server on `:8080` if there is one; otherwise it starts its own on `:8091` with a random per-start API key, stops it after 10 idle minutes, and reads `n_ctx` from `/props` to size prompts (about 3 chars per token, 60 % of context). It disables thinking, uses JSON-schema-constrained output, and strips `<think>` | Same design, but **the endpoint is a setting, not llama.cpp-specific** (§15 `llm-paths`). `Llm:Url`, `Llm:Model` and `Llm:ApiKey` name an existing OpenAI-compatible server (on the owner's main machine, Splash, which needs the model name and key in every request). Use it only after checking `/v1/models` lists `Llm:Model`: a port answering proves nothing about which model answers. Otherwise (e.g. a machine where Splash isn't approved), start our own llama.cpp from `Llm:ServerPath`/`Llm:ModelPath` on **8093** (§15 `llm-port`) with a random per-start key, stopped after 10 idle minutes. Size prompts from `/props` `n_ctx` when the server has it, else from `Llm:ContextTokens`. Verify in Phase 8 that the chosen server honours JSON-schema-constrained output; if not, fall back to JSON mode with validation and retry |
| Insights | `Insights.cs`: summaries cached per conversation, keyed on its latest message, then one pass over the numbered summaries returning `{title, summary, urgency, refs[]}` items (`burning`, `interesting`, `affecting_me`) stored as JSON in `insights(kind, json, created)`. On-demand summary button. `Redact()` regex before anything reaches the model | Same shape, adapted in §11c |
| Digest | `/api/digest`: `saved_searches(id, name, q, ..., seen_until)` with a "new" count, a global `digest_seen` timestamp in `meta`, and `POST /api/digest/seen` | Same mechanics, different sections (§11b) |
| About me | A generated profile from Claude Code prompts and `/context-save` files | **Not copied.** The Slack archiver already builds it from the same data, and two copies would drift. Revisit only if this tool needs a profile on a machine without the Slack archiver (#3) |
| Security | Localhost only, Host filtering, Origin check | Yes |
| Tests | `dotnet test`; CI on Linux with `--filter "Category!=macOS"` | Yes |

The big simplification compared with the Slack archiver: **the source is local files**, so there's no relay, no connector, no API cost and no rate limits.

## 4. Source data (verified on Claude Code 2.1.x)

All paths are under `~/.claude/`. Honour `CLAUDE_CONFIG_DIR` if it's set, and make the root configurable.

| Path | What it is | Pruned? |
|---|---|---|
| `projects/<encoded-cwd>/<sessionId>.jsonl` | Main transcript, append-only JSONL. `<encoded-cwd>` is the cwd with `/` and `.` replaced by `-`, so the name starts with `-` (careful with `ls` and globbing) | **Yes, ~30 days** |
| `projects/<encoded-cwd>/<sessionId>/subagents/agent-<id>.jsonl` + `agent-<id>.meta.json` | Subagent (Task/Agent tool) transcripts | Yes |
| `projects/<encoded-cwd>/<sessionId>/tool-results/` | Large tool outputs spilled to disk | Yes |
| `projects/<encoded-cwd>/memory/` | Auto-memory files (not transcripts) | Not by the age sweep, but `claude purge` removes them and older Claude Code versions could delete them. **Mirror raw in v1** (cheap); don't index until asked |
| `history.jsonl` | Every prompt the user typed: `{display, pastedContents, timestamp(ms), project, sessionId}`. Goes back months (oldest entry 2026-08-01), so it is **not** pruned on the same schedule | Import it: it gives prompt-level search for sessions whose transcripts are already gone |
| `sessions/<pid>.json` | One per **running** process: `{pid, sessionId, cwd, name, status, startedAt, updatedAt, ...}` | Live only. Used for pane mapping (§8). **Ignore the `*.key` files next to it, and never read, store or log `peerToken` or the `messagingSocketPath` credentials** |

Volume today: 98 main transcripts, about 430 MB under `projects/`. Single files reach several MB.

### Transcript record types (one JSON object per line, keyed by `type`)

Index these:

- `user` and `assistant`: `uuid`, `parentUuid`, `sessionId`, `timestamp` (ISO), `cwd`, `gitBranch`, `version`, `entrypoint`, `isSidechain`, `isMeta`, `isCompactSummary`, `message`.
  - `message.content` is a string or an array of blocks: `text`, `thinking`, `tool_use` (`name`, `input`), `tool_result` (`content`, which can be nested blocks), `image`.
  - Assistant `message` has `model` and `usage` (`input_tokens`, `output_tokens`, `cache_creation_input_tokens`, `cache_read_input_tokens`, ...).
- `custom-title` (`customTitle`), `agent-name` (`agentName`), `last-prompt`: session metadata. Each is repeated many times, so **the last one wins**.
- `system` (`subtype`, `content`, `compactMetadata`): keep compaction boundaries so the viewer can show "context compacted here".

Store raw but don't index: `attachment`, `queue-operation`, `tools-used`, `permission-mode`, `mode`.

**Skip entirely:** `api-request`, `api-request-blob`, `api-request-shape`, `api-request-route`, `atis-latch`, `session-owner`, `file-history-snapshot`, `file-history-delta`. These are large internal records, and `session-owner` and `api-request-route` hold account and credential routing data.

**The format is undocumented and changes between Claude Code versions.** The parser must:

- never throw on an unknown `type` or field;
- keep the raw line so everything can be re-parsed later (`POST /api/reindex` and a CLI flag);
- record the Claude Code `version` per session;
- have a test fixture per known record shape.

## 5. Archiving design

1. **Raw mirror first (the "never lose it" guarantee).** Copy every source file into `data/raw/` with the same relative layout: main JSONL, `subagents/` (with `.meta.json`), `tool-results/`, `memory/` and `history.jsonl`. Copy on change, and **never delete from the mirror**, even when the source disappears. Compression can wait. Plain copies are simpler, and 430 MB a month is fine. Mark it `ponytail: compress (gzip) files untouched for 7+ days if data/ grows past a few GB` (tracked in #1).
2. **Change detection.** A `FileSystemWatcher` on `projects/` (debounced, ~5 s) plus a full rescan every 10 minutes, and once at startup so a laptop that slept catches up. For each file, track `(path, size, mtime, sha256 of first 4 KB)`:
   - size grew and the head is unchanged → append-only. Ingest from the last byte offset.
   - size shrank or the head changed → the file was rewritten. Re-copy it and re-ingest the whole file.
   - the source is gone → set `sessions.source_deleted_at`. Keep everything.
   - **Readers never see a half-written line.** Append only whole lines (buffer up to the last `\n` of the source), and write any full re-copy to a temp name then rename it into place. Other tools read the mirror while the service writes it (§5a).
3. **Ingest into SQLite** from the mirror, not the source, so a source deletion mid-read can't lose data.
4. **Deliberate deletion.** "Never delete" also overrides a deletion the owner made on purpose (`claude purge`, a hand-deleted session). The archive therefore ships its own `purge` CLI flag and endpoint (by session, by project, or older than N days). It removes the mirror files and the index rows, and logs what it removed. The README states that `claude purge` does **not** purge the archive.
5. **Stopgap the owner can apply on day 1:** set `"cleanupPeriodDays": 99999` in `~/.claude/settings.json`. This only slows the loss, and managed settings can override it. The archive is still the real fix. Mention it in the README.

## 5a. Consumer contract (the raw mirror is a public interface)

Other local tools may read the archive, for example a project-tracking tool that backfills sessions Claude Code has already pruned. **They read files, not the service**: a file layout is a contract that still works when the service is down, and it needs no port. The archive contains no code written for any one consumer. What follows is the general contract, documented in the README and versioned.

:::diagram
```mermaid
flowchart LR
  CC["Claude Code files: projects and history.jsonl"] -->|"watch and rescan, copy"| RAW["data/raw: same layout, never deleted"]
  RAW --> DB["data/archive.db: SQLite and FTS5"]
  RAW -->|"scan as a second Claude root"| EXT["other local tools, read-only"]
  RAW -.->|"manifest.json"| EXT
  DB --> API["HTTP 5175 and MCP 5176"]
  API --> AG["agents and dashboard"]
```
:::

1. **Layout.** `data/raw/` mirrors `~/.claude/` exactly: `projects/<encoded-cwd>/<sessionId>.jsonl`, `<sessionId>/subagents/agent-<id>.jsonl` with its `.meta.json`, `<sessionId>/tool-results/`, `projects/<encoded-cwd>/memory/`, and `history.jsonl`. A tool that can scan a Claude config directory can scan the mirror unchanged.
2. **Manifest.** `data/raw/manifest.json`: `{ contract_version, source_root, last_complete_scan, files_tracked }`. Contract version 1 starts with Phase 1. A breaking layout change bumps it and the README records the change.
3. **Write rules.** Whole-line appends and temp-then-rename (§5). Nothing is deleted except by the archive's own `purge` (§5).
4. **Finding `data/`.** Data stays in `data/` inside the clone. `scripts/install-launchd.sh` writes its absolute path to `~/.config/claude-archive/data-dir` (one line, no trailing slash); consumers read that file (§15 `data-dir-discovery`).
5. **API, once a consumer needs more than files:** `GET /api/sessions?changed_since=<cursor>`, `contract_version` in `/api/status`, and per session `models` (main and subagents together), `entrypoint`, `cwd` and `source_deleted_at`.
6. **Stated limits.** The archive installs no hooks, so it cannot know which endpoint a session called. **`models` is the model name Claude Code wrote, not proof of where inference ran**: a local router can carry an Anthropic model name. The archive's open loops and summaries are leads, not confirmed facts (§11c).

## 6. Database schema (starting point)

```sql
projects(id INTEGER PK, encoded_dir TEXT UNIQUE, cwd TEXT, display_name TEXT)
sessions(id TEXT PK,                       -- sessionId
         project_id, parent_session_id,    -- set for subagents
         agent_id, kind TEXT,              -- 'main' | 'subagent'
         title, agent_name, first_prompt, last_prompt,
         cwd, git_branch, cc_version, entrypoint, models TEXT,   -- JSON array
         started_at, ended_at, message_count,
         input_tokens, output_tokens, cache_read_tokens, cache_write_tokens,
         raw_path, source_path, source_deleted_at)
messages(rowid INTEGER PK, session_id, uuid, parent_uuid, ts,
         role TEXT,                         -- user | assistant | system
         kind TEXT,                         -- text | thinking | tool_use | tool_result | compact | image
         tool_name, tool_use_id, text, is_sidechain, is_meta, raw_offset)
messages_fts USING fts5(text, tool_name, content='messages', content_rowid='rowid', tokenize='unicode61')
messages_tri USING fts5(text, content='messages', content_rowid='rowid', tokenize='trigram')  -- paste-matching, §7
prompts(ts, session_id, project, text)      -- from history.jsonl
prompts_fts USING fts5(text, content='prompts')
files_seen(path PK, size, mtime, head_hash, offset)
meta(key PK, value)                         -- schema version, last scan, digest_seen, etc.

-- Recent feed (§11a): one row per turn, filled at ingest time
turns(rowid INTEGER PK, session_id, prompt_uuid, prompt_ts, prompt_text,
      reply_uuid, reply_ts, reply_text,      -- the turn's final assistant text block
      tool_calls INTEGER, ended TEXT)        -- 'reply' | 'interrupted' | 'pending' (no reply yet)

-- Digest (§11b)
saved_searches(id INTEGER PK, name, q, project, kind, seen_until)

-- Insights (§11c)
session_summaries(session_id PK, through_uuid, json, model, created)   -- cache key: last message summarised
open_loops(id INTEGER PK, session_id, source TEXT,  -- 'heuristic' | 'ai'
           kind TEXT,                         -- question | offer | todo | interrupted | unanswered_question | follow_up
           text, ref_uuid, created, status TEXT DEFAULT 'open', resolved_at)  -- open | resolved | dismissed
insights(kind PK, json, created)              -- 'themes' | 'decisions' | 'interesting'
```

- One `messages` row per content block, not per JSONL line. Search hits then point at the exact answer paragraph or tool call.
- Indexing policy, configurable: index `text` blocks for both roles. For `tool_use`, index `tool_name` plus a short rendering of `input` (the Bash `command`, `file_path`, `pattern`). Truncate `tool_result` to about 4 KB in FTS, with the full text in the raw mirror. Index `thinking` with an off switch. Skip `image` (store a placeholder).
- **Subagent content is first-class.** Every line in a `subagents/` file carries `isSidechain: true`, and in one real sample about 62 % of all tool calls were in those files. No `is_sidechain` default may silently drop subagent content from search, stats or counts. The Recent feed's "exclude subagents" toggle is the only place they are hidden by default, and it says so.
- **Compaction summaries are not prompts.** `isCompactSummary` records are stored as user messages, but a model wrote them. Store them as `kind='compact'` and exclude them from `turns.prompt_text`, the Recent feed, "prompt with no reply" detection and the profile of what the user typed.
- Store `isMeta` and command-wrapper user messages (`<command-name>`, `<local-command-stdout>`, system reminders) with `is_meta=1` and exclude them from default search.

## 7. Search, including "find the source of this paste"

- **Keyword search:** FTS5 with filters for project, date range, role, kind, git branch, model, title and "live only". Reuse the Slack archiver's handling: fall back to quoted words when FTS5 syntax errors, and treat stray punctuation such as `C#` literally.
- **Paste search** (the owner's main use case). Text copied from a terminal or Slack differs from the stored markdown: Slack changes `**bold**` to `*bold*`, backticks vanish, lines rewrap, and smart quotes appear. Approach:
  1. Normalise both sides: strip markdown punctuation (`*_`#>|`), collapse whitespace, fold smart quotes and dashes.
  2. Store the normalised text as the trigram-indexed column.
  3. Take 3–5 distinctive 6–10-word windows from the paste, query each as a phrase on the trigram index, and rank sessions by how many windows hit.
  4. Return the best message with a confidence score.
- A **"Find source" box** at the top of the dashboard and a `find_source` MCP tool. Acceptance test: paste a 2-paragraph Claude answer as it appears after a round trip through Slack, and the correct message is the top hit.

## 8. Live herdr pane linkage (verified feasible)

The chain works today:

1. `herdr pane list` (JSON) gives each pane's `pane_id`, `tab_id`, `workspace_id`, `agent` (`"claude"`), `cwd` and `terminal_title_stripped`.
2. `herdr pane process-info --pane <pane_id>` gives `foreground_processes[].pid` for the `claude` process.
3. `~/.claude/sessions/<pid>.json` gives `sessionId`.

Poll this every ~15 s while herdr is running. Skip silently if `herdr` isn't on PATH, since herdr is optional and the tool must work without it. This gives:

- a "● live in herdr" badge on sessions that are open, with tab and pane names, and **no** badge on sessions that ended without an end event (killed, crashed, terminal closed). Never rely on an end marker. "Ended" means no live pid and no writes for the idle threshold;
- a **Focus pane** button that runs `herdr pane focus`, or `herdr agent focus` (check `-h` for the exact form);
- `locate_session` in MCP.

herdr's agent status values are `idle`, `working`, `blocked`, `done` and `unknown` (from `herdr api schema --json`, `AgentStatus`). herdr's `blocked` status feeds the Digest's "Sessions awaiting a reply" section (§11b).

**herdr CLI notes (verified):**
- `herdr <group> <cmd> --help` prints herdr's top-level help instead. Use `-h` (e.g. `herdr tab create -h`).
- The full JSON schema of every request and response comes from `herdr api schema --output <path>`.
- All commands print JSON: `{"id": ..., "result": {...}}`.

### 8a. Open in herdr (for sessions that aren't open)

The **Open in herdr** button opens a new herdr tab in the session's directory and resumes the session there. It appears on every session card, search hit and Recent card whose session isn't live. Every step uses herdr commands that exist today **(verified)**:

1. **Already live?** Focus its pane instead (as above) and stop.
2. **Running outside herdr?** If a `~/.claude/sessions/<pid>.json` with this `sessionId` has a live pid that isn't in any herdr pane, warn ("open in another terminal") and stop. Two processes resuming one session corrupt it.
3. **Directory check:** the session's `cwd` must still exist. If it doesn't (deleted worktree, moved clone), stop with a clear error and show the path. Don't guess another directory in v1.
   - The resume must run in that exact `cwd`. Claude Code finds sessions through the encoded project dir, so the repo root is not good enough if the session ran in a subfolder or worktree.
4. **Restore a pruned transcript:** if `~/.claude/projects/<encoded-cwd>/<sessionId>.jsonl` is gone, copy it back from `data/raw/`, along with its `<sessionId>/subagents/` and `tool-results/`. Otherwise `claude --resume` can't find it. **Only write files that are missing, never overwrite**, and log each restore. This is the one place the service writes into `~/.claude`. The README says that a restored and resumed session counts as **new activity** for any other tool that watches `~/.claude`.
5. **Create the tab:** `herdr tab create --cwd <cwd> --label <basename of cwd> --focus`.
   - That label matches the owner's one-tab-per-repo naming.
   - It uses the focused workspace. Add `--workspace` from an optional `Herdr:Workspace` setting.
   - The response's `result.root_pane.pane_id` is the new pane (schema: `tab_created` has `tab` and `root_pane`).
6. **Start Claude:** `herdr agent start <session title> --kind claude --pane <pane_id> -- --resume <sessionId>`. This waits until Claude is detected and ready (default timeout 30 s). On timeout, leave the tab open and show the error. Don't close it, because the user may need to see what went wrong.
7. **Bring the terminal forward.** herdr focuses the tab, but the browser stays in front. Run `open -a <Herdr:TerminalApp>` (e.g. `Ghostty`, `iTerm`, `Terminal`). Skip this step when the setting is empty.
8. The next live-mapping poll picks up the new pane, and the card switches to **Focus pane**.

**Safety:** this endpoint launches processes, so:
- it is `POST` only, behind the Origin/Host checks (§12);
- the session ID must parse as a GUID and must exist in the archive;
- `cwd` and the title come **from the database, never from the request**;
- every command is run with `ProcessStartInfo.ArgumentList` (argv), never a shell string. `pane run` and `send-text` with a composed `cd … && claude …` line are injection-prone, so don't use them.

**Without herdr** (not installed, or `Herdr:Enabled=false`), the button becomes **Copy resume command**. It copies `cd '<cwd>' && claude --resume <sessionId>` to the clipboard, still restoring a pruned transcript first. MCP's `locate_session` returns the same command. Agents get the information but can't open tabs, so there's no MCP tool that launches anything.

Later, only if asked (#2): reuse the existing tab for that repo by splitting a pane (`herdr pane split`) instead of opening a new tab.

Keep all herdr calls in one small file (`Herdr.cs`) behind a bool `Herdr:Enabled`. One file, not an interface. tmux, zellij and others can be added later if someone asks.

## 9. HTTP API

Mirror the Slack archiver's style. Content negotiation on refs: a browser gets the dashboard, `curl` and agents get markdown.

| Endpoint | Purpose |
|---|---|
| `GET /s/{sessionId}` · `GET /s/{sessionId}/{uuid}` | **Session ref** and **message ref**. Markdown for agents: the message plus N turns around it (`?n=`); every message carries its own ref; target marked `►` |
| `GET /api/search?q=&project=&from=&to=&role=&kind=&branch=&live=&limit=&sort=` | FTS search; hits carry `ref`, session title, project, timestamp and snippet |
| `POST /api/find-source` (body: pasted text) | Paste match (§7) |
| `GET /api/sessions?project=&from=&to=&q=` · `GET /api/session/{id}?offset=&limit=` | List sessions · paged transcript |
| `GET /api/projects` | Projects with session counts and last activity |
| `GET /api/prompts?q=` | Search `history.jsonl` prompts, including for pruned sessions |
| `GET /api/live` · `POST /api/live/{sessionId}/focus` · `POST /api/live/{sessionId}/open` | herdr pane mapping · focus a pane · open in herdr (§8a) |
| `POST /api/session/{sessionId}/restore` · `GET /api/session/{sessionId}/resume-command` | Restore a pruned transcript into `~/.claude/projects` · the resume command (non-herdr fallback) |
| `GET /api/stats` | Tokens, sessions per day, per project, per model |
| `GET /api/recent?limit=&before=&project=&live=&q=` · `GET /api/recent/stream` | Recent feed (§11a): newest turns first, cursor-paged · Server-Sent Events push of new turns as they're ingested |
| `GET /api/digest` · `POST /api/digest/seen` · `POST/DELETE /api/saved[/{id}]` · `GET /api/saved/{id}/new` · `POST /api/saved/{id}/seen` | Digest and saved searches, same contract as the Slack archiver |
| `GET /api/open-loops?status=&project=` · `POST /api/open-loops/{id}` (`{status}`) | List open loops · mark one resolved or dismissed |
| `GET /api/insights` · `POST /api/insights/refresh` · `GET/POST /api/summary/{sessionId}` | Insights · read or (re)build one session's summary |
| `GET /api/status` · `POST /api/rescan` · `POST /api/reindex` | Freshness, gaps, last scan, errors, `contract_version` · force a scan · re-parse from the raw mirror |
| `POST /api/purge` (`{session \| project \| older_than_days}`) | Deliberate deletion from the archive (§5). Origin-checked; the CLI flag does the same |
| `GET /raw/{sessionId}` | Download the archived JSONL |

## 10. MCP server (agents are first-class)

Use the HTTP transport on `http://localhost:5176/mcp`. Registration: `claude mcp add --transport http --scope user claude-archive http://localhost:5176/mcp`.

| Tool | Notes |
|---|---|
| `get_status` | Call first. Archive freshness, coverage floor (oldest archived date), sessions whose source was pruned, last scan errors |
| `search_messages` | Same filters as the API, plus `group_by_session` and `count_only` modes like the Slack archiver. Excludes `is_meta` and thinking by default, with flags to include them |
| `find_source` | Paste text in; ranked `{session, message ref, confidence}` out |
| `list_sessions` · `list_projects` | Filters: project, date, branch, live |
| `read_session` | Paged. **Default to a condensed view**: user prompts, assistant text, and one line per tool call (`Bash: git status`, `Edit: src/Foo.cs`). Tool results and thinking only on request. Full transcripts blow out an agent's context |
| `read_message` | One message by ref, with surrounding turns |
| `search_prompts` | Over `history.jsonl` |
| `locate_session` | Is it live in herdr, and where; otherwise the resume command |
| `recent_activity` | Newest turns across all sessions (prompt + final reply, truncated), with `since`, `project`, `live_only`. Answers "what have my sessions been doing in the last hour?" |
| `get_digest` | Same sections as the Digest tab, since a given time or the last-seen marker. Read-only: it never moves `digest_seen` |
| `list_open_loops` | Filters: status, project, kind. Each item has its session and message ref |
| `get_session_summary` | The cached structured summary (§11c). Prefer it over `read_session` when an agent only needs the gist |
| `get_insights` | Themes, decisions and most-interesting items, each with session refs |

`search_messages` and `list_sessions` include each session's one-line summary when one exists, so agents can triage without opening transcripts.

Tool descriptions must document the FTS5 syntax and the ref format, as the Slack archiver's `Mcp.cs` does. Ship `skills/claude-archive/SKILL.md` so phrases like "search my past sessions", "which session did we discuss X in" and "find where Claude said this" route to this MCP. Never return redacted content unredacted (§12).

## 11. Dashboard (`wwwroot/index.html`, single file, no build step)

- **Branding:** the page title is "Claude Archive". The favicon (also used as the brand mark in the rail) is `wwwroot/favicon.svg`, built the same way as the Slack archiver's, which shows Slack's logo with an archive box badge in the bottom right. Here it's a **Claude-style spark with the same archive box badge**:
  - **Base:** a terracotta starburst (`#D97757`), about 12 tapered rays radiating from the centre, scaled to about 80 % of the 64×64 viewBox so the badge sits clear of it. Draw an original shape evoking the Claude mark. Don't copy Anthropic's official logo file, since the repo is public.
  - **Badge:** the Slack archiver's box geometry, recoloured to Claude's palette (dark `#141413`/`#3D3929` body, terracotta lid, white strokes):
    ```svg
    <!-- archive box badge (from slack-archive-service/wwwroot/favicon.svg; recolour fills) -->
    <rect x="35" y="43" width="25" height="18" rx="3" fill="#4A154B" stroke="#fff" stroke-width="2"/>
    <rect x="32" y="37" width="31" height="8" rx="2.5" fill="#7C3085" stroke="#fff" stroke-width="2"/>
    <rect x="42" y="48.5" width="11" height="3.5" rx="1.75" fill="#fff"/>
    ```
  - Link it with `<link rel="icon" href="/favicon.svg" type="image/svg+xml">`.
  - Check it at 16 px in a browser tab next to the Slack Archive tab. Both should read as "logo + box" at a glance.
  - Use a Claude-flavoured UI palette (warm off-white `#F5F4EE` background and terracotta accents in light mode; `#262624` background in dark), not the Slack aubergine.
- **Layout:** a left rail (**Recent**, Search, Sessions, Digest, Insights, Live, Stats, Status), with Recent as the landing page, then a sidebar of projects (by last activity, with counts), a session list, and a reading pane.
- **Search:** a "Find source" paste box, keyword search with filter chips, highlighted snippets, and `/?q=` deep links.
- **Transcript view:**
  - markdown rendering of user and assistant text;
  - tool calls collapsed to one line, expandable to input and result;
  - thinking collapsed;
  - subagent runs nested under the tool call that started them;
  - compaction boundaries marked;
  - per-message **copy ref** and **copy text** buttons;
  - the session header shows title, project, branch, models, dates, token totals, live badge, **Focus pane** or **Open in herdr**, and **Download raw**.
- **Live:** every herdr pane running Claude, its session title, status (idle or working, from herdr), and a click to focus.
- **Stats:** sessions per day, tokens per day, per project and per model. Keep it to a few simple charts drawn with inline SVG, and add no chart library.
- **Status:** last scan, files tracked, mirror size, parse errors (with the offending line ref), sessions whose source was pruned ("only in archive"), and the coverage floor.
- **Dark and light**, keyboard-first: `/` focuses search, `j`/`k` move through results.

### 11a. Recent: latest prompts and responses across all sessions

This is the landing page and the closest thing to "search all my tabs at once".

- **What it shows:** a single reverse-chronological stream of **turns** from every session. A turn is one typed user prompt plus the final assistant text reply.
  - Each card shows the project, session title, timestamp, live badge (and herdr tab/pane), and **Focus pane** or **Open in herdr**.
  - The prompt shows in full, up to about 6 lines with expand.
  - The reply is truncated to about 10 lines, with expand and **open in session** (message ref).
  - Tool calls show as a count ("ran 14 tools"), expandable to the one-line list.
- **Building turns at ingest:** a user record whose content is a string and is not meta, a command wrapper or a tool result starts a turn. The turn ends at the next such prompt.
  - `reply_text` is the last assistant `text` block before that point.
  - `ended='pending'` while Claude is still working, or the session is waiting with no reply yet. `'interrupted'` when the next prompt arrives with no assistant text.
  - Exclude subagent transcripts by default (toggle).
- **Live updates:** new turns are pushed over SSE (`/api/recent/stream`) as the watcher ingests them. The ~5 s debounce means the feed trails the terminal by seconds. A "N new" pill appears instead of jumping the scroll position.
- **Filters:** project, live sessions only, today / 24 h / 7 d, and a quick text filter (FTS over prompt and reply).
- **Grouping toggle:** "flat" (pure time order) or "latest per session" (one card per session, its most recent turn). The latter doubles as an all-sessions overview: what is each tab doing right now?
- **Cost:** none. This is a query over `turns`, with no AI involved.

### 11b. Digest: what changed since you last looked

Use the same mechanics as the Slack archiver: a `digest_seen` marker (default: 7 days ago), **Mark all seen**, and per-saved-search `seen_until`. The sections differ, because every message here is yours or your sessions'.

**The Digest is pull-only.** The archive sends no notifications, emails or nudges. It shows facts about single sessions when you look. Follow-through across projects, and anything a person must confirm, belongs to other tools.

1. **Sessions awaiting a reply:** sessions whose last turn ended with Claude asking for something and no reply since. Detect it from heuristic open loops (below) of kind `unanswered_question` or `todo` only (`question` and `offer` appear in Insights, not here; §15 `heuristic-loops-in-digest`), plus herdr's `agent_status` for live panes (check which values herdr reports, e.g. `blocked`/`waiting` vs `idle`). Sort oldest-waiting first.
2. **Open loops:** new since the last visit (§11c).
3. **Saved searches with new matches,** for example a Jira key, a repo name or a person's name. Saved from any search with **Save search**.
4. **Activity since last visit,** per project: sessions touched, turns, and new sessions started. Each row links to the Recent feed, filtered.
5. **Sessions that will soon exist only in the archive:** source files older than `cleanupPeriodDays - 3` days. Informational, to show the archive doing its job.

### 11c. Insights and open loops (local AI, plus heuristics that need none)

**Open loops** are things left unfinished. They have two sources and land in one `open_loops` table.

- **Heuristic** (Phase 7, no model), computed at ingest for each session's **final** turn:
  - `question`: the final assistant text block ends with `?`, or its last paragraph starts with a question.
  - `offer`: the final text ends with an offer, e.g. "Want me to …", "Should I …", "Shall I …".
  - `interrupted`: a `tool_use` with no matching `tool_result`, or a prompt with no assistant reply, once the session has been idle for over 30 minutes.
  - `todo`: the last task-list tool call (`TodoWrite`, or whatever the current Claude Code version emits; check the fixtures) still has incomplete items.
  - `unanswered_question`: an `AskUserQuestion` tool call with no answer.
  - A new user prompt in that session auto-resolves its heuristic loops (`status='resolved'`). A new prompt proves a reply, not that the work was finished, so nothing in the archive is ever marked "done".
  - **Heuristic loops are leads, labelled as such.** In a human review of a sibling tool's detector, "ends with a question" was the weakest signal, and every guess that "the AI could continue alone" was wrong. The UI and MCP say "possible open loop", and ranking puts `unanswered_question` and `todo` above `question` and `offer`.
  - **Noise exclusions, configurable** (`OpenLoops:ExcludeFolders`, `OpenLoops:ExcludeEntrypoints`): sessions in temp folders (always), headless `claude -p` / `sdk-cli` runs (default on), sessions in which only the "user" spoke (usually an agent's prompt to a subagent, or a test), and any folders the owner lists.
- **AI** (Phase 8): the per-session summary returns an `open_loops` array (below), stored with `source='ai'`. These catch things heuristics can't, e.g. "agreed to revisit the retry policy after the load test".
- The user can mark a loop **resolved** or **dismissed**. A dismissed AI loop is not re-created when the summary is regenerated: match on session plus normalised text.

**Session summaries** (Phase 8). This is the core of Insights and the main improvement to search and MCP.

- **When:** a session gets summarised once it has been idle for 30 minutes and has changed since `through_uuid`. Add a nightly catch-up pass and a **Summarise** button.
- **Input:** a condensed transcript of prompts and assistant text, plus one line per tool call. Drop tool results and thinking. Run it through `Redact()` first.
  - Claude Code's own `isCompactSummary` messages are ready-made summaries of everything before a compaction, so use them in place of the turns they cover.
  - If the input is still over budget, keep the opening prompt and the tail, and drop the middle, as the Slack archiver does.
- **Output (JSON-schema-constrained):**
  ```json
  { "title": "…", "one_line": "…", "summary": "2-4 sentences",
    "outcome": "done | in_progress | abandoned | unclear",
    "decisions": ["…"], "open_loops": [{"kind": "todo|follow_up|question|blocked", "text": "…"}],
    "artifacts": {"repos": [], "files": [], "prs": [], "tickets": []} }
  ```
  Fill `artifacts` from the transcript where possible (`gh pr create` output, paths from Edit/Write calls, `[A-Z]+-\d+` keys) and let the model only add to them.
- **Insights tab** (rebuilt daily, or on **Refresh**). One pass over numbered one-line summaries from the last 7 days, using the Slack archiver's `{title, summary, refs[]}` item shape:
  - **Themes:** what most of the week's work went into, with related sessions merged.
  - **Decisions:** a log of decisions across sessions, newest first, each linked to its session and message.
  - **Most interesting:** notable discoveries, gotchas and approaches worth reusing.
  - **Open loops:** all open items, grouped by project, with resolve/dismiss buttons.
- **Session header** in the transcript view shows the summary, outcome, decisions and artifacts.
- **If no local model is available**, everything else keeps working. Insights shows a banner, as the Slack archiver does, and the heuristic open loops still populate.

## 12. Security and privacy

- Bind to `127.0.0.1` only. Apply Host-header filtering and an Origin check on every state-changing endpoint, copying the Slack archiver.
- `data/` is `chmod 700` and gitignored, and contains `.gitignore` itself as belt and braces.
- **Redaction in outputs:** transcripts can contain tokens and keys pasted by users or printed by tools.
  - Keep the raw mirror verbatim; it's the archive.
  - Apply a redaction pass to everything served by the API, the MCP server, the dashboard and the markdown export. Cover common credential shapes: AWS keys, GitHub `gh*_` tokens, `sk-` keys, JWTs, `Bearer ...`, PEM blocks, `password=`, and connection strings.
  - Show a `[REDACTED:<kind>]` marker.
  - The FTS index stores redacted text, so secrets aren't searchable either.
  - Add a unit test per pattern.
- Never ingest `sessions/*.key`, `peerToken`, `session-owner` or `api-request-route` records.
- Never claim where inference ran: the archive records model names only (§5a).
- No outbound network calls at all. AI features (§11c) use a **local llama.cpp model only**, on `127.0.0.1`. Text is redacted before it reaches the model. When the service starts its own server, it uses a random per-start API key. Never send transcripts to a hosted API, including Claude.
- The SSE stream and every new endpoint go through the same Host/Origin checks.

## 13. Phases (each ends shippable, with tests)

0. **Repo on GitHub.** Create the public `Servant-Software-LLC/claude-archive-service` repo, add CI, and file **one issue per deferred item** (§15 `track-deferrals`): gzip compression of cold raw files, reusing a repo's herdr tab with pane split, an About-me profile, and support for other agents.

1. **Archive only (do this first, the clock is ticking).** Skeleton project, raw mirror (including `subagents/`, `tool-results/`, `memory/` and `history.jsonl`), whole-line and temp-then-rename writes, `manifest.json` (contract v1), the data-dir pointer, watcher and rescan, launchd install script, backup script, `purge`, `/api/status`. Acceptance: deleting a source file does not remove it from `data/raw/`; a restart resumes from offsets; a reader polling the mirror during heavy appends never reads a partial line; and a tool that scans a Claude config directory can be pointed at `data/raw/` unchanged.
2. **Parse + index + search API.** Includes the consumer API from §5a (`changed_since` on `/api/sessions`, `contract_version` in `/api/status`). Parser with fixtures per record type, schema, FTS, redaction, `history.jsonl` import, `/api/search`, `/s/...` refs as markdown, reindex.
3. **MCP + skill.** All tools in §10, condensed `read_session`, skill file, README registration steps. Acceptance: a fresh Claude session using only the MCP can answer "which session did we discuss <topic> in, and what was decided?"
4. **Dashboard + Recent feed.** Search, sessions, transcript viewer, status, and the Recent feed (§11a) as the landing page, with the `turns` table, SSE and `recent_activity` in MCP. Stats can come last.
5. **Find source.** Trigram index, normalisation, ranking, the acceptance test in §7.
6. **herdr live linkage + Open in herdr.** Polling, badges, Focus, Open in herdr (§8a) with transcript restore, the copy-resume fallback, and `locate_session`. The Recent feed gains live badges and Focus/Open buttons. Acceptance: pick a session pruned from `~/.claude/projects`, click **Open in herdr**, and Claude resumes it in a new tab labelled with the repo name.
7. **Digest + heuristic open loops.** Saved searches, the `digest_seen` marker, the §11b sections, heuristic loops with auto-resolve, done/dismiss, and `get_digest` and `list_open_loops` in MCP. Still no AI.
8. **Local AI insights.** `Llm.cs` (port the Slack archiver's), session summaries with idle trigger and cache, AI open loops, the Insights tab, the summary in the session header, `get_session_summary`, `get_insights`, and summaries in search and list results.
9. **Polish.** Stats page, keyboard shortcuts, compression of cold raw files if needed.

## 14. Testing

- xUnit, as in the reference repo. All fixtures are **synthetic** JSONL written by hand from the shapes in §4, with one fixture per record type. Add new ones whenever a new Claude Code version adds a type.
- Key tests:
  - append-only incremental ingest from an offset;
  - a rewritten or truncated file triggers a full re-ingest;
  - a source deletion leaves the archive intact;
  - unknown record types are stored, not thrown;
  - redaction patterns;
  - paste-match normalisation, including the Slack round trip;
  - turn building: a normal reply, a reply after many tool calls, interrupted, pending, and meta/command-wrapper prompts excluded;
  - each heuristic open-loop kind, and auto-resolve on a new prompt (status `resolved`);
  - noise exclusions: a temp-folder session, an `sdk-cli` session and a user-only session raise no open loop;
  - a compaction summary never becomes a turn's prompt or a "prompt with no reply";
  - subagent content is returned by default search and counted in stats;
  - mirror writes: a concurrent reader never sees a partial line, and a rewrite is atomic;
  - `purge` removes exactly what it names and nothing else;
  - digest "since" logic and saved-search `seen_until`;
  - summary caching: an unchanged session is not re-summarised. Use a fake `LocalLlm` with canned JSON, and never require a real model in tests;
  - a dismissed AI loop survives summary regeneration;
  - Open in herdr: restore writes only missing files and never overwrites; the command argv is built from DB values; a non-GUID or unknown ID is rejected; a cross-origin POST is rejected. Unit-test against a fake herdr runner, and never open real tabs in tests;
  - an MCP tool smoke test;
  - the Host/Origin rejection test.
- CI: GitHub Actions on Linux, `dotnet build && dotnet test --filter "Category!=macOS"`.

## 15. Open questions for the owner

Answer these in the review. The repo org, name, visibility and licence are already settled (see the note at the top).

:::question
{"id":"llm-port","title":"Which port does the archive\u0027s own llama.cpp server use (the plan said 8092)?","mode":"single","options":["8093","Let the OS pick a free port at each start","Another fixed port (say which)"],"recommended":"8093","rationale":"Answered in review: consult the network registry and pick a non-conflicting port. The registry\u0027s \u0027Free ranges\u0027 lists 8093 as unused in the 80xx inference block; 8092 is another tool\u0027s dashboard and 8091 a benchmark tool\u0027s. Resolved to 8093, kept as a setting.","target":"human","answer":["Consule the network-registry repo and decide on a none conflicting port yourself."]}
:::

:::question
{"id":"service-ports","title":"Keep 5175 (HTTPS dashboard) and 5176 (HTTP MCP)?","mode":"single","options":["Keep 5175 / 5176","Move to another pair (say which)"],"recommended":"Keep 5175 / 5176","rationale":"Neither port is registered in the network registry, so the review comment\u0027s condition (move only on a conflict) does not apply. Residual risk: Vite dev servers fall back to 5175/5176 when 5173 is busy; the service fails loudly on a bind error and both ports are settings. Register them when the service is first installed.","target":"human","answer":["Keep 5175 / 5176"]}
:::

:::question
{"id":"data-dir-discovery","title":"How do other local tools find the archive\u0027s data folder?","mode":"single","options":["data/ in the clone, plus a pointer file ~/.config/claude-archive/data-dir written by the install script","A fixed per-user default (~/Library/Application Support/claude-archive on macOS, $XDG_DATA_HOME/claude-archive on Linux), overridable","Configured by hand in each consuming tool"],"recommended":"data/ in the clone, plus a pointer file ~/.config/claude-archive/data-dir written by the install script","rationale":"The first option keeps the reference implementation\u0027s shape (data/ beside the code, which the backup script and the CLAUDE.md sqlite examples assume) and gives consumers one fixed place to look. The second is the platform convention but moves data away from the repo the owner backs up. The third pushes the problem onto every consumer.","target":"human","answer":["data/ in the clone, plus a pointer file ~/.config/claude-archive/data-dir written by the install script"]}
:::

:::question
{"id":"purge-policy","title":"When the owner deletes transcripts on purpose (claude purge), what does the archive do?","mode":"single","options":["Keep everything; the archive has its own explicit purge command","Notice claude purge and delete the same sessions from the archive"],"recommended":"Keep everything; the archive has its own explicit purge command","rationale":"The archive cannot tell a purge from the 30-day sweep: in both cases the files just disappear. Following deletions would reopen the exact loss the tool exists to prevent. An explicit purge keeps the decision with the owner.","target":"human","answer":["Keep everything; the archive has its own explicit purge command"]}
:::

:::question
{"id":"index-thinking","title":"Index thinking blocks by default (stored and searchable, hidden from default results)?","mode":"bool","recommended":"Yes","rationale":"Thinking often holds the reasoning behind a decision, which is what \u0027why did we pick X?\u0027 searches want. It is hidden by default so results stay readable, and there is an off switch. The cost is index size.","target":"human","answer":["true"]}
:::

:::question
{"id":"llm-paths","title":"Which local model and llama.cpp server binary on each machine (Llm:ServerPath, Llm:ModelPath)? Should the archive ever reuse a server that is already running, and if so which one?","mode":"free-text","rationale":"Needed only from Phase 8. The owner\u0027s machine has several local servers (llama.cpp, Splash, PAIR facades) on shared ports. Reuse is allowed only after checking the model id (\u00A73), so naming the intended model is what makes reuse safe. These are per-machine settings, never committed.","target":"human","answer":["On this machine, we should use Splash.  On my work machine, since Splash isn\u0027t approved, then fall back to llama.cpp)"]}
:::

:::question
{"id":"machine-column","title":"Add a machine column now so transcripts from other machines can be imported later?","mode":"bool","recommended":"No","rationale":"YAGNI: multi-machine sync is a v1 non-goal, and the raw mirror keeps everything needed to re-index with a machine column later.","target":"human","answer":["false"]}
:::

:::question
{"id":"slack-crosslink","title":"Cross-link with the Slack archiver (show \u0027pasted to Slack\u0027 when a Slack message you posted matches an assistant message)?","mode":"single","options":["Leave it out of v1; revisit after Phase 5","Add it in v1 after Phase 5","Never; keep the tools independent"],"recommended":"Leave it out of v1; revisit after Phase 5","rationale":"It\u0027s cheap once paste search (Phase 5) exists, since both stores are local SQLite. But it couples two tools, and the Slack archiver may live on a different machine. Phase 5\u0027s paste search already answers the main question by hand.","target":"human","answer":["Never; keep the tools independent"]}
:::

:::question
{"id":"heuristic-loops-in-digest","title":"Should heuristic (non-AI) open loops appear in the Digest\u0027s \u0027Sessions awaiting a reply\u0027 by default, given they are low-precision leads?","mode":"single","options":["Yes, ranked and labelled \u0027possible\u0027, with the noise exclusions on","Only unanswered_question and todo kinds; question and offer only in Insights","No; show them only in Insights"],"recommended":"Only unanswered_question and todo kinds; question and offer only in Insights","rationale":"An unanswered AskUserQuestion or an incomplete task list is a strong signal. A reply ending in \u0027?\u0027 was the weakest signal in a real human review of a similar detector, and \u0027Want me to...\u0027 offers are often rhetorical. Keeping the Digest to strong signals stops it becoming noise you learn to ignore.","target":"human","answer":["Only unanswered_question and todo kinds; question and offer only in Insights"]}
:::

:::question
{"id":"changed-since-phase","title":"Which phase adds the consumer API (changed_since cursor and contract_version in /api/status)?","mode":"single","options":["Phase 2, with the search API","Only when a consumer asks for it"],"recommended":"Phase 2, with the search API","rationale":"The first known consumer reads files, so the API isn\u0027t urgent. But changed_since is a few lines over sessions.updated_at once the index exists, and adding it with the other session endpoints avoids reshaping the API later.","target":"agent","answer":["Phase 2, with the search API"]}
:::

:::question
{"id":"track-deferrals","title":"Nothing tracks the work this plan defers. Once the GitHub repo exists, file issues for it?","mode":"single","options":["File one \u0027later\u0027 issue listing all of them","File one issue each","Leave them untracked; this plan records them"],"recommended":"File one \u0027later\u0027 issue listing all of them","rationale":"Deferred items: gzip compression of cold raw files (\u00A75), reusing a repo\u0027s existing herdr tab with pane split (\u00A78a), an About-me profile (\u00A73), and the v1 non-goals (other agents, multi-machine sync, cloud hosting). Once this plan is archived, these sentences are the only record. Nothing can be filed until the repo is created on GitHub.","target":"human","answer":["File one issue each"]}
:::
