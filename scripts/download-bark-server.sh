#!/usr/bin/env bash
# 下载便携版 bark-server 到 <repo>/runtime/bark-server/<os-arch>/，
# 供 HomeAvServerLauncher 在本机拉起（无需 Docker）。用法：bash scripts/download-bark-server.sh [版本，默认 v2.4.0]
set -euo pipefail

VERSION="${1:-v2.4.0}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OS="$(uname -s | tr '[:upper:]' '[:lower:]')"
ARCH="$(uname -m)"

case "$OS" in
  darwin) PLATFORM="darwin" ;;
  linux) PLATFORM="linux" ;;
  *) PLATFORM="unknown" ;;
esac
case "$ARCH" in
  arm64|aarch64) AARCH="arm64" ;;
  x86_64|amd64) AARCH="amd64" ;;
  *) AARCH="amd64" ;;
esac

case "$PLATFORM-$AARCH" in
  darwin-arm64) ASSET="bark-server_darwin_arm64" ;;
  darwin-amd64) ASSET="bark-server_darwin_amd64" ;;
  linux-arm64) ASSET="bark-server_linux_armv8" ;;
  linux-amd64) ASSET="bark-server_linux_amd64" ;;
  *) echo "不支持的平台：${PLATFORM}/${AARCH}（Windows 请手动下载 bark-server_windows_amd64.exe 放到 runtime/bark-server/）" >&2; exit 1 ;;
esac

DEST="$ROOT/runtime/bark-server"
mkdir -p "$DEST"
URL="https://github.com/Finb/bark-server/releases/download/${VERSION}/${ASSET}"
echo "下载 bark-server ${VERSION}: $URL"
curl -fL --retry 3 -o "$DEST/bark-server" "$URL"
chmod +x "$DEST/bark-server"
ls -lh "$DEST/bark-server"
echo "已下载到 $DEST/bark-server"
