#!/usr/bin/env bash
# mount-smb.sh — 被 LaunchAgent com.homeavserver.mount-smb 调用（登录用户身份，gui 域）。
# 挂载 + 掉线看门狗二合一：
#   1) 未挂载的共享 → 挂到固定路径 ~/mnt/{盘符}
#   2) 已挂载但已死的（NAS 掉线/重启后留下的死挂载）→ 强制卸载后重挂
# 凭据自动取自登录用户钥匙串（Finder 同一套），无任何密码文件。
# 用系统 `mount -t smbfs` 把 //<user>@<SMB_SERVER>/{盘符} 挂到 ~/mnt/{盘符}（Next 配置目录默认 <dataDir>/config），
# 路径永不随重挂载漂移。`-o nobrowse` 让这些目录不进 Finder 桌面/侧栏。
#
# LaunchAgent plist 用 KeepAlive=true + ThrottleInterval=30：
# 本脚本每次退出后 launchd 30s 后自动再跑一次 → 形成常驻体检循环（看门狗）。
# NAS 整体不可达（tcp445 关）时在脚本内退避（sleep 90 + 每 5min 频控一次日志）：
# launchd 30s 后重跑 + 脚本自身 90s 退避 = NAS 关机期间每 ~2min 探一次，而不是每 30s
# 全量猛试 mount 把日志刷爆（历史上 /tmp/mount-smb.log 曾因此长到 125MB）。
#
# 必须由【登录用户】运行：root 钥匙串无此 SMB 凭据 → Authentication error（已实测）。
# LaunchDaemon(root) 方案因此不可行，只能 LaunchAgent(gui 域)。
set -u

NAS="${SMB_SERVER:?请先设置 SMB_SERVER（SMB 服务器地址）}"
SMB_USER="${SMB_USER:-user}" # 覆盖：SMB_USER=xxx（裸账号；密码取自钥匙串）
# 可选：如果 SMB 账号是域账号，需设置 SMB_DOMAIN / SMB_UPN 以通过 SMB 鉴权。
SMB_DOMAIN="${SMB_DOMAIN:-}"
SMB_UPN="${SMB_UPN:-}" # 完整 UPN，仅作钥匙串查密码回退
MNT_DIR="${HOMEAV_MNT_DIR:-$HOME/mnt}"
CONFIG="${HOMEAV_DRIVES_CONFIG:-$HOME/Library/Application Support/HomeAvServer/config/drives-config.json}"
LOG="/tmp/mount-smb.log"
# 旧版 root LaunchDaemon 留下的 root 属主日志会挡住用户写日志；不可写就降级到 /dev/null
[ -w "$LOG" ] || LOG="/dev/null"

log() { echo "$(date '+%F %T') $*" >>"$LOG"; }

# 日志频控：同一标识（key）5 分钟内只记一次，防止 NAS 关机/鉴权失败长循环时刷屏。
log_rate() {
  local key="$1" path now last=0
  shift
  path="/tmp/mount-smb-msg-${key}"
  [ -f "$path" ] && last="$(cat "$path" 2>/dev/null || echo 0)"
  now=$(date +%s)
  if [ $(( now - last )) -ge 300 ]; then
    echo "$now" > "$path"
    log "$*"
  fi
}

LETTERS="$(python3 - "$CONFIG" <<'PY'
import json, sys
print(" ".join(d["letter"] for d in json.load(open(sys.argv[1])) if d.get("letter")))
PY
)"
[ -n "$LETTERS" ] || { log "drives-config 无盘符"; exit 1; }

# NAS 整体可达性快速探测（tcp445）。不可达 → 退避，别每 30s 全量猛试。
# nc 返回 0 = 445 开着 → 继续正常体检（NA S 可达但鉴权失败仍会进入下方 mount 重试）。
if ! nc -z -w 2 "$NAS" 445 >/dev/null 2>&1; then
  log_rate "down" "NAS 不可达（${NAS}:445），退避 90s"
  sleep 90
  exit 0
fi

# 密码从登录钥匙串读取（不落文件）。域账号下 mount_smbfs 无法自动匹配钥匙串，
# 需显式拼入 URL（密码短暂出现在 mount 进程参数里，单用户机器可接受）。
SMB_PASS="$(security find-internet-password -s "$NAS" -a "$SMB_USER" -w 2>/dev/null)"
[ -n "$SMB_PASS" ] || SMB_PASS="$(security find-internet-password -s "$NAS" -a "$SMB_UPN" -w 2>/dev/null)"

# 3s 超时探测挂载点：只有「卡住超时」才算死。死 SMB 挂载才会永久 hang；
# 快速返回（含权限/EIO 等瞬时非 0）都视为存活。
# 2026-12 实测教训：曾把「快速返回但退出码非 0」也判死，结果健康盘被周期性误判
#   → 强制卸载→重挂→再误判 的自我循环，期间还出现真实挂载失败。故回退为仅 hang 判死。
probe_live() {
  local mp="$1" pid i
  ( ls "$mp" >/dev/null 2>&1 ) &
  pid=$!
  for i in 1 2 3 4 5 6 7 8 9 10; do
    kill -0 "$pid" 2>/dev/null || break
    sleep 0.3
  done
  if kill -0 "$pid" 2>/dev/null; then
    kill "$pid" 2>/dev/null
    wait "$pid" 2>/dev/null
    return 1 # 卡住超时 = 死
  fi
  wait "$pid" 2>/dev/null
  return 0 # 快速返回即活
}

# 3s 超时强制卸载（死挂载的 umount 也可能卡）
force_umount() {
  local mp="$1" pid i
  ( umount -f "$mp" >/dev/null 2>&1 ) &
  pid=$!
  for i in 1 2 3 4 5 6 7 8 9 10; do
    kill -0 "$pid" 2>/dev/null || break
    sleep 0.3
  done
  if kill -0 "$pid" 2>/dev/null; then
    kill "$pid" 2>/dev/null
    wait "$pid" 2>/dev/null
  else
    wait "$pid" 2>/dev/null
  fi
}

fails=0
auth_hit=0 # NAS 鉴权被拒时置 1，触发整轮退避（防止 30s 一次猛试把 NAS 会话堵死）
for L in $LETTERS; do
  mp="${MNT_DIR}/${L}"
  if mount | grep -q "on ${mp} "; then
    if probe_live "$mp"; then
      continue # 已挂且存活
    fi
    # 首次判死先不斩：等 2s 二次确认。巡检期间其它盘的强制卸挂会让 SMB 连接争用，
    # 导致本盘 ls 瞬时超 3s 被误判死（2026-12 实测整盘循环因此而起）；
    # 二次确认仍死才是真死账，再拆挂重挂。
    sleep 2
    if probe_live "$mp"; then
      continue
    fi
    log "${L} 死挂载（${mp}），二次确认后强制卸载重挂"
    force_umount "$mp"
    sleep 1
  else
    log_rate "unmounted-${L}" "${L} 未挂载（${mp}），尝试挂载"
    mkdir -p "$mp"
  fi
  ok=0
  for _ in 1 2 3; do
    errf="/tmp/mount-smb-err-${L}.$$"
    if [ -n "${SMB_PASS:-}" ]; then
      # 域账号：//<domain>;<user>@<SMB_SERVER>/<share>（如 NAS 要求域）
      mount -t smbfs -o nobrowse "//${SMB_DOMAIN};${SMB_USER}:${SMB_PASS}@${NAS}/${L}" "$mp" 2>"$errf"
    else
      # 无密码可读时回退旧形式（靠钥匙串自动匹配）
      mount -t smbfs -o nobrowse "//${SMB_USER}@${NAS}/${L}" "$mp" 2>"$errf"
    fi
    if [ $? -eq 0 ]; then
      ok=1
      rm -f "$errf"
      break
    fi
    # 鉴权被拒（rc77/Authentication error）＝ NAS 侧会话可能被拆挂循环撑爆/临时拒绝，
    # 记录下来整轮退避，别继续逐个盘猛试。
    if grep -qiE "authentication|rejected the connection|access denied" "$errf" 2>/dev/null; then
      auth_hit=1
    fi
    rm -f "$errf"
    sleep 3
  done
  if [ "$ok" -eq 1 ]; then
    log "✓ ${L} 已挂载（${mp}）"
  else
    log_rate "fail-${L}" "✗ ${L} 挂载失败（${mp}）"
    fails=1
    # 鉴权被拒：不再继续逐个盘猛试，直接退出循环进入降温
    [ "$auth_hit" -eq 1 ] && break
  fi
done

# NAS 鉴权被拒（会话被高频拆挂撑爆/临时拒绝/锁定）：整轮退避 300s，别再 30s 一次猛试。
# 退避期间进程保持存活 → launchd 不会重启新实例 → NAS 有时间释放过期会话。
if [ "$auth_hit" -eq 1 ]; then
  log_rate "auth-reject" "NAS 拒绝 SMB 鉴权（疑似会话被拆挂循环撑爆），降温 300s 后重试"
  sleep 300
fi

[ "$fails" -eq 0 ]