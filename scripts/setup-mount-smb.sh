#!/usr/bin/env bash
# setup-mount-smb.sh — 根治「重挂载变盘符」：把共享从 Finder 的 /Volumes/<SMB_SERVER>-{N}
# 换成挂到固定路径 ~/mnt/{盘符} 的真实挂载点。
#
# 关键设计：挂载必须用【登录用户】身份跑 —— 系统 `mount -t smbfs` 自动从该用户的登录钥匙串
# 取 SMB 凭据（Finder 同一套）。不能放 root LaunchDaemon：root 的钥匙串里没有该凭据，
# 会 "Authentication error"（2026-09-06 已实测，见 /tmp/mount-smb.log）。所以：
#   - 本安装脚本用 sudo 跑（改目录属主、装文件）
#   - 实际挂载用 sudo -u <用户> 以登录用户身份执行
#   - 开机自愈用 ~/Library/LaunchAgents（gui 域、用户身份）而非 /Library/LaunchDaemons
#
# 流程：① 卸载 /Volumes/<SMB_SERVER>-* 与 ~/mnt/* 旧挂载
#       ② ~/mnt/{盘符} 换成用户属主的真实目录（去掉符号链接）
#       ③ 装 mount-smb.sh + LaunchAgent（KeepAlive=true：常驻掉线看门狗，每 30s 体检）
#       ④ 加载 LaunchAgent 并轮询等待挂载（首次有钥匙串弹窗，点「允许」）
#       ⑤ 验证；未挂上的盘保持已挂好的不动，看门狗继续自愈重试（不回滚）
#
# 用法：sudo -E bash scripts/setup-mount-smb.sh
set -euo pipefail

NAS="${SMB_SERVER:?请先设置 SMB_SERVER（SMB 服务器地址）}"
SMB_USER="${SMB_USER:-user}" # 覆盖：SMB_USER=<username>（需对应钥匙串条目）
SMB_DOMAIN="${SMB_DOMAIN:-}" # 域账号时设置，如 outlook.com
SMB_UPN="${SMB_UPN:-}"       # 完整 UPN（钥匙串查密码回退）
if [ -n "${SUDO_USER:-}" ]; then
  USER_NAME="$SUDO_USER"
  HOME="$(dscl . -read "/Users/$SUDO_USER" NFSHomeDirectory 2>/dev/null | awk '{print $2}')"
else
  USER_NAME="$(id -un)"
fi
USER_UID="$(id -u "$USER_NAME")"
MNT_DIR="${HOME}/mnt"
SRC="$(cd "$(dirname "$0")" && pwd)/mount-smb.sh"
# 挂载脚本常驻当前项目 scripts/ 目录（不再复制到 ~/Scripts）
DST="$SRC"
LA_DIR="${HOME}/Library/LaunchAgents"
PLIST="${LA_DIR}/com.homeavserver.mount-smb.plist"
CONFIG="${HOMEAV_DRIVES_CONFIG:-${HOME}/Library/Application Support/HomeAvServer/config/drives-config.json}"
LETTERS=(G H I J K L M N O P)

echo "挂载根目录: ${MNT_DIR}"
echo "配置文件 : ${CONFIG}"
echo "登录名   : ${SMB_USER}（凭据取自登录用户 ${USER_NAME} 的钥匙串）"
echo "挂载身份 : ${USER_NAME}（uid ${USER_UID}）"

# ---- 1) 卸载旧的 /Volumes Finder 挂载 + ~/mnt 残留挂载 ----
echo "== ① 卸载 /Volumes/<SMB_SERVER>-* 与 ~/mnt/* 旧挂载 =="
for d in /Volumes/"${NAS}"*; do
  [ -d "$d" ] || continue
  sudo umount "$d" 2>/dev/null || true
  sudo rmdir "$d" 2>/dev/null || true
done
for l in "${LETTERS[@]}"; do
  sudo umount "${MNT_DIR}/${l}" 2>/dev/null || true
done
echo "✓ 旧挂载已卸载"

# ---- 2) ~/mnt/{盘符} 换成用户属主的真实目录 ----
echo "== ② ~/mnt 换成真实目录（属主 ${USER_NAME}）=="
for l in "${LETTERS[@]}"; do
  p="${MNT_DIR}/${l}"
  [ -L "$p" ] && rm "$p"
  mkdir -p "$p"
  chown "$USER_NAME" "$p"
done
echo "✓ 已创建 10 个用户属主真实目录"

# ---- 3) 安装挂载脚本 + LaunchAgent（gui 域，用户身份）----
echo "== ③ 安装 LaunchAgent =="
sudo chmod 700 "$DST"
sudo chown "$USER_NAME" "$DST"
mkdir -p "$LA_DIR"
sudo tee "$PLIST" >/dev/null <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.homeavserver.mount-smb</string>
  <key>ProgramArguments</key>
  <array>
    <string>/bin/bash</string>
    <string>${DST}</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>SMB_SERVER</key><string>${NAS}</string>
    <key>SMB_USER</key><string>${SMB_USER}</string>
    <key>SMB_DOMAIN</key><string>${SMB_DOMAIN:-}</string>
    <key>SMB_UPN</key><string>${SMB_UPN:-}</string>
    <key>HOMEAV_DRIVES_CONFIG</key><string>${CONFIG}</string>
  </dict>
  <key>RunAtLoad</key><true/>
  <!-- KeepAlive=true：脚本退出后 30s 自动再跑 → 常驻掉线看门狗（每 30s 体检一次） -->
  <key>KeepAlive</key><true/>
  <key>ThrottleInterval</key><integer>30</integer>
  <key>StandardOutPath</key><string>/tmp/mount-smb.log</string>
  <key>StandardErrorPath</key><string>/tmp/mount-smb.log</string>
</dict>
</plist>
EOF
sudo chown "$USER_NAME" "$PLIST"
# 清掉旧版 root LaunchDaemon 留下的 root 属主日志，否则用户身份写日志全被拒
sudo rm -f /tmp/mount-smb.log
echo "✓ ${DST} + ${PLIST}"

# ---- 4) 加载 LaunchAgent（gui 域、用户身份）并轮询等待挂载 ----
# 由 Agent 自己以登录用户身份挂载：钥匙串授权弹窗能在 GUI 会话里正常出现（点「允许」后
# 永久记住），而不是用 sudo -u 在非 GUI 上下文硬调（弹窗出不来 → 静默失败）。
echo "== ④ 加载 LaunchAgent（gui/${USER_UID}）并等待挂载 =="
echo "   如弹「钥匙串」授权对话框请点「允许」（只弹一次，之后永久记住）"
sudo launchctl bootout "gui/${USER_UID}" "$PLIST" 2>/dev/null || true
sudo -u "$USER_NAME" launchctl bootstrap "gui/${USER_UID}" "$PLIST"

echo "等待挂载（最多 90s，期间可点钥匙串授权）..."
deadline=$(( $(date +%s) + 90 ))
while [ "$(date +%s)" -lt "$deadline" ]; do
  missing=0
  for l in "${LETTERS[@]}"; do
    mount | grep -q "on ${MNT_DIR}/${l} " || { missing=1; break; }
  done
  if [ "$missing" -eq 0 ]; then
    break
  fi
  sleep 3
done

# ---- 5) 验证 ----
echo "== ⑤ 验证挂载 =="
FAILED=()
for l in "${LETTERS[@]}"; do
  p="${MNT_DIR}/${l}"
  if mount | grep -q "on ${p} "; then
    echo "✓ ${l} 已挂载（${p}）"
  else
    echo "✗ ${l} 未挂载"
    FAILED+=("$l")
  fi
done

if [ ${#FAILED[@]} -gt 0 ]; then
  echo "⚠ 部分盘未挂载: ${FAILED[*]} —— 已挂好的保持不变，Agent 继续每 30s 自愈重试"
  echo "  常见原因：该共享已挂在别处（File exists）→ 先 umount 那处，再手动跑一次"
  echo "  ${DST}；或 NAS 该共享暂不可用。"
  echo "  失败原因（/tmp/mount-smb.log）："
  tail -n 15 /tmp/mount-smb.log 2>/dev/null || true
  echo "  验证：ls ~/mnt/{盘符}（真实挂载点）；server 驱动器页「保存」一次即可看到全部盘。"
  exit 1
fi

echo
echo "🎉 全部 ${#LETTERS[@]} 个盘已挂载到固定路径 ~/mnt/{盘符}，重挂载 / 重启后不再漂移。"
echo "LaunchAgent 已加载（KeepAlive=true 看门狗）：登录自启，每 30s 体检，掉线死挂载自动卸载重挂。"
echo "日志 /tmp/mount-smb.log；卸载：launchctl bootout gui/${USER_UID} ${PLIST}"
