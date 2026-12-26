#!/usr/bin/env bash
# check-mounts.sh — 只读诊断：驱动器重新挂载后，核对 ~/mnt/{盘符} 符号链接是否仍指向
# 存在且内容匹配的挂载点。只读，不修改任何挂载/配置。
#
# 背景：macOS 对 NAS 多次重挂载会生成 <SMB_SERVER>、<SMB_SERVER>-1、… 多个挂载点，
# ~/mnt/{盘符} 是指向其中一个的符号链接。重新挂载后编号可能漂移 → 链接失效 →
# server（drives-config.json 的 mountPath）不认盘。
#
# 用法：
#   scripts/check-mounts.sh                # 默认读 Next 配置目录的 drives-config.json
#   scripts/check-mounts.sh <config-path>  # 指定 drives-config.json 位置
set -u

MNT_DIR="${HOME}/mnt"
CONFIG="${1:-${HOME}/Library/Application Support/HomeAvServer/config/drives-config.json}"
NAS_NAME="${SMB_SERVER:-<SMB_SERVER>}"

if [ ! -f "$CONFIG" ]; then
  echo "找不到配置文件: $CONFIG"
  exit 1
fi

echo "== 1) ~/mnt 符号链接是否可访问 =="
for l in "$MNT_DIR"/*; do
  [ -L "$l" ] || continue # 只处理符号链接（-e 对失效链接为 false，会漏报）
  letter="$(basename "$l")"
  tgt="$(readlink "$l" 2>/dev/null)"
  if [ -e "$l" ]; then
    echo "  OK   $letter -> $tgt"
  else
    echo "  失效 $letter -> $tgt"
  fi
done

echo
echo "== 2) /Volumes/${NAS_NAME}* 挂载点顶层目录 =="
for d in /Volumes/${NAS_NAME}*; do
  [ -d "$d" ] || continue
  echo "  $(basename "$d"):"
  ls "$d" 2>/dev/null | sed 's/^/    - /'
done

echo
echo "== 3) drives-config.json 期望的 folders 与实际挂载比对 =="
python3 - "$CONFIG" <<'PY'
import json, os, sys
cfg = sys.argv[1]
with open(cfg) as f:
    drives = json.load(f)
for d in drives:
    letter = d.get("letter", "")
    mp = d.get("mountPath", "")
    folders = d.get("folders", [])
    exists = os.path.isdir(mp)
    if exists:
        print(f"  [OK] {letter}: {mp}")
    else:
        print(f"  [失效] {letter}: {mp} —— 重新挂载后编号漂移了吗？参考第 2 步选择正确的挂载点重指符号链接")
        continue
    for fo in folders:
        full = os.path.join(mp, fo)
        if os.path.isdir(full):
            print(f"         ✓ {fo} 存在")
        else:
            print(f"         ✗ {fo} 不存在（{mp} 下找不到）")
PY

echo
echo "== 4) 重指符号链接命令模板（先按第 2 步内容匹配正确的挂载点 N）=="
echo "    ln -s /Volumes/${NAS_NAME}-<N> ~/mnt/<盘符>"
echo "    示例: ln -s /Volumes/${NAS_NAME}-8 ~/mnt/H"
echo
echo "修复后：在播放页点「强制刷新」，或重启 HomeAvServerHeadless 触发重扫。"
