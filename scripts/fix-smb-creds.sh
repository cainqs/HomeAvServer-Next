#!/usr/bin/env bash
# fix-smb-creds.sh — 修复 NAS 挂载鉴权反复失效的问题。
#
# 背景：这台 NAS 是「微软账号」，SMB 登录名是 UPN `<user>@<domain>`。
#   但 macOS 的 mount_smbfs 命令行无法在 URL 里表达含 `@` 的账号，只能按「裸账号 user」
#   去钥匙串取密码。于是钥匙串里存在两条：UPN 一条（Finder 用）、裸账号一条（mount 用）。
#   一旦改了 NAS/微软账号密码，Finder 会更新 UPN 那条，而 mount 用的裸账号那条就过期了
#   → 挂载报 "Authentication error (rc77)"。本脚本把 UPN 那条的正确密码同步给裸账号那条。
#
# 用法（改过密码后）：
#   1) Finder「连接服务器 smb://<SMB_SERVER>」用 UPN + 新密码连一次并勾选「记住密码」（验证密码正确）
#   2) bash scripts/fix-smb-creds.sh
#   3) launchctl kickstart -k gui/$(id -u)/com.homeavserver.mount-smb
#
# 全程不打印密码明文。
set -u
SERVER="${SMB_SERVER:?请先设置 SMB_SERVER（SMB 服务器地址）}"
UPN="${SMB_UPN:-<user>@<domain>}"     # Finder 里能登录的完整账号
BARE="${SMB_BARE:-user}"               # mount-smb.sh 挂载使用的裸账号（SMB_USER）
PROTO="${SMB_PROTO:-smb }"

pw="$(security find-internet-password -s "$SERVER" -a "$UPN" -w 2>/dev/null)"
if [ -z "$pw" ]; then
  echo "✗ 读不到「$UPN」在「$SERVER」的密码。请先在 Finder「连接服务器 smb://$SERVER」用该账号+当前密码连一次并勾选记住密码，再运行本脚本。"
  exit 1
fi

security delete-internet-password -s "$SERVER" -a "$BARE" >/dev/null 2>&1
if security add-internet-password -s "$SERVER" -a "$BARE" -r "$PROTO" -w "$pw" >/dev/null 2>&1; then
  unset pw
  echo "✓ 已把「$UPN」的密码同步到挂载用的裸账号「$BARE」条目"
  echo "  触发重挂：launchctl kickstart -k gui/$(id -u)/com.homeavserver.mount-smb"
else
  unset pw
  echo "✗ 写入裸账号「$BARE」条目失败"
  exit 1
fi
