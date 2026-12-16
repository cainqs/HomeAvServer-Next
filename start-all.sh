#!/bin/bash
# 一键启动所有 home server 项目（幂等，可反复执行）
#   1) 挂载视频盘 G–P              → Server/mount-video-drives.sh
#   2) Headless app (3100/3200)    → Server/HomeAvServerHeadless
#   flaresolverr 由 Docker 管理（--restart unless-stopped，随 Docker Desktop 自启，9099:8191）
#   javlibrary 已并入 headless（3200）：全部 /api/* + 网页 /crawler + 定时任务，不再单独以 9091 进程启动
set -uo pipefail

DEPLOY="${HOMESERVER_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)}"
log() { echo "[$(date '+%H:%M:%S')] $*"; }

# 1) 挂载视频盘
log "1/3 挂载视频盘 G–P"
if [ -x "$DEPLOY/mount-video-drives.sh" ]; then
  "$DEPLOY/mount-video-drives.sh"
else
  log "  跳过：未找到 $DEPLOY/mount-video-drives.sh"
fi

# 2) Headless app
log "2/3 启动 Headless app (3100/3200)"
if pgrep -f "HomeAvServerHeadless" >/dev/null 2>&1; then
  log "  HomeAvServerHeadless 已在运行，跳过"
else
  (cd "$DEPLOY" && nohup ./HomeAvServerHeadless >> "$DEPLOY/app.log" 2>&1 &)
  log "  HomeAvServerHeadless 已启动"
fi

log "完成。端口：9099(flaresolverr, Docker) 3100/3200(headless，含 javlibrary API 与网页 /crawler)"
