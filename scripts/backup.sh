#!/bin/sh
# Back up data/ safely, even while the service is running.
#
#   scripts/backup.sh [destination]     (default: ~/Backups/claude-archive)
#
# Each run creates <destination>/claude-archive-<timestamp>/ and points <destination>/latest at it.
# - archive.db is copied with SQLite's online backup and integrity-checked.
# - raw/ (the archive itself) and everything else is copied with rsync; files unchanged since the previous
#   backup are hard-linked to it, so repeat backups only take space for what is new.
set -eu

repo=$(cd "$(dirname "$0")/.." && pwd)
data="$repo/data"
dest=${1:-"$HOME/Backups/claude-archive"}

[ -f "$data/archive.db" ] || { echo "No archive at $data/archive.db" >&2; exit 1; }
command -v sqlite3 >/dev/null || { echo "sqlite3 not found" >&2; exit 1; }
case "$dest" in *"'"*) echo "Destination path can't contain a single quote" >&2; exit 1 ;; esac

existed=$([ -d "$dest" ] && echo 1 || true)
mkdir -p "$dest"
dest=$(cd "$dest" && pwd)
case "$dest/" in "$data/"*)
  [ -n "$existed" ] || rmdir "$dest"
  echo "Destination can't be inside data/" >&2; exit 1 ;;
esac

target="$dest/claude-archive-$(date +%Y%m%d-%H%M%S)"
before=$(du -sk "$dest" | cut -f1)
mkdir "$target"
chmod 700 "$target"
trap 'echo "Backup failed; removing incomplete $target" >&2; rm -rf "$target"' EXIT

# 1. Database: online backup, then verify the copy.
sqlite3 "$data/archive.db" ".timeout 30000" ".backup '$target/archive.db'"
check=$(sqlite3 "$target/archive.db" "PRAGMA integrity_check;")
[ "$check" = "ok" ] || { echo "Integrity check failed: $check" >&2; exit 1; }

# 2. Everything else; hard-link files unchanged since the last backup.
link=""
[ -d "$dest/latest" ] && link="--link-dest=$dest/latest/"
# shellcheck disable=SC2086 # $link is intentionally empty or one argument
rsync -a $link --exclude '/archive.db' --exclude '/archive.db-wal' --exclude '/archive.db-shm' --exclude '/service.log' \
  "$data/" "$target/"

trap - EXIT
ln -sfn "$(basename "$target")" "$dest/latest"

files=$(sqlite3 "$target/archive.db" "SELECT COUNT(*) FROM files_seen;")
added=$(( ($(du -sk "$dest" | cut -f1) - before) / 1024 ))
echo "Backed up $files archived files to $target (${added} MB new on disk)"
