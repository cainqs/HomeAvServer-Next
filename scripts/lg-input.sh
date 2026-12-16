#!/bin/bash
# lg-input.sh - LG UltraFine Ergo 32UN880 输入源一键切换（在 Mac 侧运行）
#
# 依赖: m1ddc (brew install m1ddc)，Apple Silicon / macOS 26 实测可用。
#       （旧 ddcctl 在 macOS 26 已失效，勿用。）
#
# 实测映射（均走 LG 的 input-alt 通道，本型号标准 0x60 通道不可用，
#          且 get input 恒返回 0，无法软件读当前信号源）：
#   hdmi1 = 144   （Windows 台式机, 已验证 ✅）
#   typec = 209   （Mac Mini m4, 已验证 ✅ 2026-12-14 实测 0xD1；210=0xD2 曾残留为假成功）
#   hdmi2 = 145   （暂未接设备，编码为 m1ddc 文档候选值，未实测）
#   dp    = 208   （暂未接设备，编码为 m1ddc 文档候选值，未实测）
#
# 用法:
#   bash scripts/lg-input.sh hdmi1
#   bash scripts/lg-input.sh typec
#   bash scripts/lg-input.sh hdmi1|hdmi2|dp|typec|windows|mac

M1DDC="${M1DDC:-$(command -v m1ddc)}"
[ -n "$M1DDC" ] && [ -x "$M1DDC" ] || { echo "错误: 未找到 m1ddc，请先 brew install m1ddc" ; exit 1; }

case "$1" in
  hdmi1|win|windows)
    "$M1DDC" set input-alt 144
    echo "-> 已切到 HDMI1 (Windows)"
    ;;
  typec|usb-c|mac|m)
    "$M1DDC" set input-alt 209
    echo "-> 已切回 USB-C (Mac)"
    ;;
  hdmi2)
    "$M1DDC" set input-alt 145
    echo "-> 已尝试切到 HDMI2（该口当前无设备；编码未实测，若画面未变请手动确认）"
    ;;
  dp)
    "$M1DDC" set input-alt 208
    echo "-> 已尝试切到 DP（该口当前无设备；编码未实测，若画面未变请手动确认）"
    ;;
  *)
    echo "用法: bash scripts/lg-input.sh hdmi1|hdmi2|dp|typec  (别名: windows/mac)"
    echo "      已实测: hdmi1=144(Windows), typec=209(Mac)"
    exit 1
    ;;
esac