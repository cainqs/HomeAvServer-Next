#!/bin/bash
# Next 单机版 macOS 原子部署：
#   1) 只允许从干净的 origin/main 发布；2) 先构建前端并发布到临时目录；
#   3) 在 launcher 目录内准备完整引擎，原子切换目录并保留上一版；
#   4) 等待旧桌面壳→启动器→引擎/PG/Redis/Bark 全部退出且端口释放后再启动；
#   5) 健康检查失败自动切回上一版。
set -euo pipefail

REPO_ROOT="${HOMEAV_REPO_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
DESKTOP_ROOT="${HOMEAV_DESKTOP_ROOT:-$REPO_ROOT/publish/desktop-macos}"
LAUNCHER_DIR="${HOMEAV_LAUNCHER_DIR:-$DESKTOP_ROOT/launcher}"
ENGINE_DIR="$LAUNCHER_DIR/engine"
APP_PATH="${HOMEAV_DESKTOP_APP:-$DESKTOP_ROOT/HomeAvDesktop.app}"
DATA_DIR="${HOMEAV_DATA_DIR:-$HOME/Library/Application Support/HomeAvServer}"
DOTNET="${HOMEAV_DOTNET:-$HOME/.dotnet/dotnet}"
APP_PORT="${HOMEAV_APP_PORT:-4300}"
JELLYFIN_PORT="${HOMEAV_JELLYFIN_PORT:-4340}"
PG_PORT="${HOMEAV_PG_PORT:-19097}"
REDIS_PORT="${HOMEAV_REDIS_PORT:-19098}"
BARK_PORT="${HOMEAV_BARK_PORT:-9096}"
PORTS=("$APP_PORT" "$JELLYFIN_PORT" "$PG_PORT" "$REDIS_PORT" "$BARK_PORT")
STAGE=""
NEW_ENGINE=""
BACKUP_ENGINE=""
SWITCHED=0

log() { echo "[$(date '+%H:%M:%S')] $*"; }
fail() { echo "[ERROR] $*" >&2; exit 1; }

cleanup_stage() {
  if [ -n "$STAGE" ] && [ -d "$STAGE" ] && [[ "$STAGE" == /tmp/homeav-next-publish.* ]]; then
    rm -rf "$STAGE"
  fi
  if [ -n "$NEW_ENGINE" ] && [ -d "$NEW_ENGINE" ]; then
    rm -rf "$NEW_ENGINE"
  fi
}
trap cleanup_stage EXIT

ports_released() {
  for port in "${PORTS[@]}"; do
    if lsof -nP -iTCP:"$port" -sTCP:LISTEN >/dev/null 2>&1; then return 1; fi
  done
  return 0
}

desktop_pids() {
  pgrep -f "^${APP_PATH}/Contents/MacOS/HomeAvDesktop$" 2>/dev/null || true
}

wait_stopped() {
  local timeout_ticks="${1:-80}"
  for _ in $(seq 1 "$timeout_ticks"); do
    if [ -z "$(desktop_pids)" ] && ports_released; then return 0; fi
    sleep 0.5
  done
  return 1
}

stop_running() {
  local pids
  pids="$(desktop_pids)"
  if [ -n "$pids" ]; then
    log "发送 TERM 给桌面壳：$(echo "$pids" | tr '\n' ' ')"
    for pid in $pids; do kill -TERM "$pid" 2>/dev/null || true; done
  fi
  if ! wait_stopped 80; then
    log "等待优雅退出超时；端口状态："
    for port in "${PORTS[@]}"; do
      lsof -nP -iTCP:"$port" -sTCP:LISTEN 2>/dev/null | tail -1 || true
    done
    return 1
  fi
  log "旧进程链已退出，全部端口已释放"
}

wait_healthy() {
  local url="http://127.0.0.1:${APP_PORT}/api/auth/status"
  for _ in $(seq 1 60); do
    if curl -fsS --max-time 2 "$url" >/dev/null 2>&1; then return 0; fi
    sleep 1
  done
  return 1
}

start_app() {
  open -a "$APP_PATH"
  wait_healthy
}

rollback() {
  log "新版本健康检查失败，开始回滚"
  stop_running || true
  local failed="$LAUNCHER_DIR/engine.failed.$(date '+%Y%m%d-%H%M%S')"
  [ -d "$ENGINE_DIR" ] && mv "$ENGINE_DIR" "$failed"
  mv "$BACKUP_ENGINE" "$ENGINE_DIR"
  SWITCHED=0
  if start_app; then
    log "回滚成功，上一版已恢复运行"
  else
    log "回滚后仍不健康，请检查 $DATA_DIR/logs"
  fi
}

cd "$REPO_ROOT"
log "部署预检：origin/main、干净工作区、构建工具"
command -v git >/dev/null || fail "缺少 git"
command -v lsof >/dev/null || fail "缺少 lsof"
command -v rsync >/dev/null || fail "缺少 rsync"
[ -x "$DOTNET" ] || fail "找不到 dotnet：$DOTNET"
[ -d "$APP_PATH" ] || fail "找不到桌面壳：$APP_PATH"
[ -d "$ENGINE_DIR" ] || fail "找不到当前部署目录：$ENGINE_DIR"
git fetch origin main --quiet
[ -z "$(git status --porcelain --untracked-files=no)" ] || fail "工作区有未提交改动，拒绝部署"
HEAD_SHA="$(git rev-parse HEAD)"
MAIN_SHA="$(git rev-parse origin/main)"
[ "$HEAD_SHA" = "$MAIN_SHA" ] || fail "HEAD($HEAD_SHA) 不是 origin/main($MAIN_SHA)，拒绝部署"
log "发布提交：${HEAD_SHA:0:7}"

log "构建 Web UI（生成目录已 gitignore）"
bash web-ui/build.sh
[ -f HomeAvServer/wwwroot/portal/index.html ] || fail "Web UI 构建产物不存在"

STAGE="$(mktemp -d /tmp/homeav-next-publish.XXXXXX)"
log "发布引擎到临时目录：$STAGE"
"$DOTNET" publish HomeAvServerHeadless/HomeAvServerHeadless.csproj \
  -c Release -r osx-arm64 --self-contained true -o "$STAGE" --nologo -v:q
[ -x "$STAGE/HomeAvServerHeadless" ] || fail "临时发布目录缺少 HomeAvServerHeadless"

NEW_ENGINE="$LAUNCHER_DIR/engine.new.$$"
mkdir -p "$NEW_ENGINE"
rsync -a --delete \
  --exclude appsettings.json --exclude '*.local.json' \
  "$STAGE/" "$NEW_ENGINE/"

mkdir -p "$LAUNCHER_DIR/engine-backups"
BACKUP_ENGINE="$LAUNCHER_DIR/engine-backups/engine-$(date '+%Y%m%d-%H%M%S')-${HEAD_SHA:0:7}"
log "等待旧服务链停止"
stop_running || fail "旧服务链未能在超时内完全退出，未切换版本"

log "原子切换引擎目录；回滚副本：$BACKUP_ENGINE"
mv "$ENGINE_DIR" "$BACKUP_ENGINE"
mv "$NEW_ENGINE" "$ENGINE_DIR"
NEW_ENGINE=""
SWITCHED=1

if start_app; then
  log "部署成功：${HEAD_SHA:0:7}，门户端口 $APP_PORT"
  log "上一版保留在：$BACKUP_ENGINE"
  exit 0
fi

if [ "$SWITCHED" = 1 ]; then rollback; fi
fail "部署失败，详见 $DATA_DIR/logs 与 $LAUNCHER_DIR/engine-backups"
