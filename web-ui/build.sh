#!/usr/bin/env bash
# Build the unified React UI and copy it into HomeAvServer/wwwroot/portal/.
# Run BEFORE `dotnet publish` so the frontend is bundled into the published app.
# Only uses node for a one-time build — the UI is served by the C# PortalService (3000), never by node.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
UI_DIR="$ROOT/web-ui"
DIST="$UI_DIR/dist"
PORTAL="$ROOT/HomeAvServer/wwwroot/portal"

if [ ! -d "$UI_DIR/node_modules" ]; then
  echo "Installing dependencies..."
  (cd "$UI_DIR" && npm install)
fi

echo "Building web UI..."
(cd "$UI_DIR" && npm run build)

if [ ! -d "$DIST" ]; then
  echo "Build output not found: $DIST" >&2
  exit 1
fi

mkdir -p "$PORTAL"

# Clear stale hashed assets from previous builds before copying the fresh ones
rm -rf "$PORTAL/assets"

cp -R "$DIST/." "$PORTAL/"
echo "Web UI published to $PORTAL"
