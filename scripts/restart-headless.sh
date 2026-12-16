#!/bin/bash
# restart-headless.sh —— 安全重启本机 HomeAvServerHeadless：
#   ① 停掉所有遗留实例（SIGINT → SIGTERM → KILL），② 确认 3 个端口全释放，
#   ③ 只启动一个实例，④ 等待并验证端口 + 返回 PID。
# 防止「旧实例占住端口、新实例成孤儿」的部署事故（2026-12-15 修复）。
set -u
SERVER_DIR="${HOMESERVER_DIR:-${1:-$HOME/Server}}"
DOTNET="$HOME/.dotnet/dotnet"
PORTS=(3000 3100 3200)
LOGP="$SERVER_DIR/app.log"

log() { echo "[$(date '+%H:%M:%S')] $*"; }

# 1) 停掉全部 headless 实例
log "① 停止全部 HomeAvServerHeadless 实例…"
for sig in INT TERM KILL; do
  if ! pgrep -f "HomeAvServerHeadless" >/dev/null 2>&1; then break; fi
  for pid in $(pgrep -f "HomeAvServerHeadless"); do kill -$sig "$pid" 2>/dev/null; done
  sleep 3
done

# 2) 确认端口全释放
log "② 校验端口释放…"
released=""
for p in "${PORTS[@]}"; do
  if lsof -nP -iTCP:"$p" -sTCP:LISTEN >/dev/null 2>&1; then
    log "  ❌ 端口 $p 仍被占用："
    lsof -nP -iTCP:"$p" -sTCP:LISTEN | tail -1
    released=1
  fi
done
if [ -n "$released" ]; then log "端口未释放，中止启动。"; exit 1; fi
log "  ✅ 3000/3100/3200 均已释放"

# 3) 启动唯一实例
log "③ 启动 headless（后台，日志 → ${LOGP}）…"
cd "$SERVER_DIR" || { log "目录不存在：$SERVER_DIR"; exit 1; }
[ -f HomeAvServerHeadless.dll ] || { log "未找到 HomeAvServerHeadless.dll"; exit 1; }
nohup "$DOTNET" HomeAvServerHeadless.dll >> "${LOGP}" 2>&1 &
NEWPID=$!

# 4) 验证
log "④ 等待启动并验证…"
sleep 7
ok=1
for p in "${PORTS[@]}"; do
  nc -z 127.0.0.1 "$p" >/dev/null 2>&1 && log "  端口 $p ✅" || { log "  端口 $p ❌"; ok=0; }
done
if [ "$ok" = 1 ]; then log "✅ 重启完成，PID=$NEWPID"; else log "⚠️ 启动异常，请查看 ${LOGP}"; fi
echo "$NEWPID"