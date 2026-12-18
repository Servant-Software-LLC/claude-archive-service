#!/bin/sh
# Starts the service at login and keeps it running (macOS).
#   Undo: launchctl bootout gui/$(id -u)/local.claude-archive && rm ~/Library/LaunchAgents/local.claude-archive.plist
# Also writes ~/.config/claude-archive/data-dir, the pointer other local tools read to find the archive.
set -eu
REPO="$(cd "$(dirname "$0")/.." && pwd)"
DOTNET="$(command -v dotnet)" || { echo "dotnet not on PATH" >&2; exit 1; }
LABEL=local.claude-archive
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
DATA="$REPO/data"

mkdir -p "$DATA" && chmod 700 "$DATA"
CONF="${XDG_CONFIG_HOME:-$HOME/.config}/claude-archive"
mkdir -p "$CONF"
printf '%s\n' "$DATA" > "$CONF/data-dir"

# herdr (optional) and the terminal app are looked up on this PATH.
EXTRA_PATH="$(dirname "$DOTNET"):/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
if command -v herdr >/dev/null 2>&1; then EXTRA_PATH="$(dirname "$(command -v herdr)"):$EXTRA_PATH"; fi
if command -v claude >/dev/null 2>&1; then EXTRA_PATH="$(dirname "$(command -v claude)"):$EXTRA_PATH"; fi

mkdir -p "$HOME/Library/LaunchAgents"
cat > "$PLIST" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>$LABEL</string>
  <key>ProgramArguments</key><array>
    <string>$DOTNET</string><string>run</string><string>-c</string><string>Release</string>
    <string>--project</string><string>$REPO/src/ClaudeArchive</string>
  </array>
  <key>WorkingDirectory</key><string>$REPO/src/ClaudeArchive</string>
  <key>EnvironmentVariables</key><dict>
    <key>DOTNET_ROOT</key><string>$(dirname "$DOTNET")</string>
    <key>PATH</key><string>$EXTRA_PATH</string>
  </dict>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>ProcessType</key><string>Background</string>
  <key>StandardOutPath</key><string>$DATA/service.log</string>
  <key>StandardErrorPath</key><string>$DATA/service.log</string>
</dict></plist>
PLIST
launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null || true
launchctl bootstrap "gui/$(id -u)" "$PLIST"
echo "Installed $LABEL. Dashboard: https://localhost:5175  MCP: http://localhost:5176/mcp"
echo "Log: $DATA/service.log   Data dir pointer: $CONF/data-dir"
