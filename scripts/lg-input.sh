#!/bin/bash
# lg-input.sh - 显示器输入源一键切换（在 Mac 侧运行）
#
# 依赖: m1ddc (brew install m1ddc)，Apple Silicon / macOS 26 实测可用。
#       （旧 ddcctl 在 macOS 26 已失效，勿用。）
#
# 输入源映射（均走 input-alt 通道，标准 0x60 通道可能不可用，
#          且 get input 恒返回 0，无法软件读当前信号源）：
#   hdmi1 = 144   （输入源 1）
#   typec = 209   （输入源 4）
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
    echo "-> 已切到 HDMI1"
    ;;
  typec|usb-c|mac|m)
    "$M1DDC" set input-alt 209
    echo "-> 已切到 USB-C"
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
    echo "      编码: hdmi1=144, hdmi2=145, dp=208, typec=209"
    exit 1
    ;;
esac