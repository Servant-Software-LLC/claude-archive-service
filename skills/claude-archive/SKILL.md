---
name: claude-archive
description: Search or read the user's past Claude Code sessions, kept by claude-archive-service (every project, including transcripts Claude Code has already deleted). Use whenever the user says "search my past sessions", "which session did we discuss X in", "find where Claude said this", "what did we decide about X", "have I asked this before", "find that conversation", or refers to earlier Claude Code work that is not in the current context.
---

# Claude archive

`claude-archive-service` keeps a copy of every Claude Code transcript on this machine, before Claude Code deletes it, and serves it through the `claude-archive` MCP server (`http://localhost:5176/mcp`).

## How to use it

1. Call `get_status` first. It says how fresh the archive is and gives its coverage floor, the oldest session it holds. Sessions pruned before the archive was installed are not there, so no results before the floor mean nothing.
2. Find with `search_messages`: an FTS5 query plus project, date, role, kind, branch and model filters. Quote file names, flags and ids (`"appsettings.json"`). Use `group_by_session` to see which sessions discussed something, and `count_only` to size a broad query. `list_sessions` finds a session by title, project or date. `search_prompts` searches only what the user typed, and reaches further back.
3. Read with `read_message` (a hit's ref, with the turns around it) or `read_session` (a whole session, condensed: prompts, replies and one line per tool call). Ask for `full=true` only when the tool output or the thinking matters.
4. Cite what you found with its ref: `http://localhost:5176/s/<session>/<uuid>`.

## Reading results

- Text is redacted: `[REDACTED:<kind>]` marks a credential that was removed. Never try to recover it.
- `(subagent)` marks a subagent's session; its parent is named in `list_sessions`.
- `(only in archive)` means Claude Code has deleted the transcript; the archive is now the only copy.

## If the MCP is not connected

Everything is also available over HTTP: `curl -s 'http://localhost:5176/api/search?q=<FTS5>'`, and a ref fetched with curl returns markdown. If the service is not running, say so.
