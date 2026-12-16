#!/usr/bin/env bash
# 编译 HomeAvDesktop 的 macOS WebView 壳并打包 HomeAvDesktop.app
# 用法：./build.sh [输出目录]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$ROOT/../.." && pwd)"
OUT_DIR="${1:-$REPO/publish/desktop-macos}"
APP_NAME="HomeAvDesktop.app"
BUNDLE="$OUT_DIR/$APP_NAME"

if ! command -v swift >/dev/null 2>&1; then
  echo "错误：未找到 swift（需要安装 Xcode 或 Command Line Tools）" >&2
  exit 1
fi

echo "编译 HomeAvDesktop（release）..."
swift build -c release --package-path "$ROOT"
BIN_DIR="$(swift build -c release --package-path "$ROOT" --show-bin-path)"
BIN="$BIN_DIR/HomeAvDesktop"
[[ -x "$BIN" ]] || { echo "错误：未找到可执行文件 $BIN" >&2; exit 1; }

echo "打包 $BUNDLE"
rm -rf "$BUNDLE"
mkdir -p "$BUNDLE/Contents/MacOS" "$BUNDLE/Contents/Resources"
cp "$ROOT/Info.plist" "$BUNDLE/Contents/Info.plist"
cp "$BIN" "$BUNDLE/Contents/MacOS/HomeAvDesktop"
chmod +x "$BUNDLE/Contents/MacOS/HomeAvDesktop"
cp "$REPO/HomeAvDesktop/native-bridge.js" "$BUNDLE/Contents/Resources/native-bridge.js"

# 图标资源
for f in AppIcon.icns MenuBarIcon.png MenuBarIcon@2x.png; do
  if [ -f "$ROOT/Resources/$f" ]; then
    cp "$ROOT/Resources/$f" "$BUNDLE/Contents/Resources/$f"
  fi
done

# 如果已发布启动器，顺手复制到 App 同目录，便于开箱启动本机服务
LAUNCHER_SRC="$REPO/publish/launcher-osx-arm64/HomeAvServerLauncher"
if [ -f "$LAUNCHER_SRC" ] && [ ! -f "$OUT_DIR/HomeAvServerLauncher" ]; then
  cp "$LAUNCHER_SRC" "$OUT_DIR/HomeAvServerLauncher"
  chmod +x "$OUT_DIR/HomeAvServerLauncher"
  echo "已复制启动器：$OUT_DIR/HomeAvServerLauncher"
fi

codesign --force --sign - "$BUNDLE" >/dev/null 2>&1 || echo "警告：codesign 失败（可忽略）"
xattr -dr com.apple.quarantine "$BUNDLE" 2>/dev/null || true
echo "完成：$BUNDLE"
