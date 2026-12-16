#!/bin/bash
# 兼容旧部署的一键启动入口：优先使用 HomeAvServerLauncher（推荐），否则尝试直接运行 Headless。
set -uo pipefail
DEPLOY="${HOMESERVER_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)}"
cd "$DEPLOY" || exit 1

if [ -x ./HomeAvServerLauncher ]; then
  exec ./HomeAvServerLauncher --mode server "$@"
fi
if [ -x ./HomeAvServerHeadless ]; then
  exec ./HomeAvServerHeadless "$@"
fi
echo "未找到 HomeAvServerLauncher 或 HomeAvServerHeadless，请先构建/发布（见 docs/USAGE.md）。" >&2
exit 1
