#!/usr/bin/env bash
# recrawl-missing.sh — 补爬缺失元数据（独立脚本，不经 server API）。
#
# 实现：直接运行 scripts/recrawl_missing.py —— 从 PostgreSQL 读取信息不全的 AV，
# 用 FlareSolverr 逐个重新抓已存 url 的详情页，把能解析到的缺失字段写回 DB；
# 没爬到页面就跳过。配置见脚本头部（默认读 ~/Library/Application Support/HomeAvServer/config/appsettings.json 的 Crawler: 段，
# 可被环境变量/命令行参数覆盖）。
#
# 用法：
#   scripts/recrawl-missing.sh              # 全部缺失记录
#   scripts/recrawl-missing.sh 50           # 只补爬前 50 条（试跑）
#   scripts/recrawl-missing.sh --dry-run    # 只列出目标，不爬不改库
set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec python3 "${SCRIPT_DIR}/recrawl_missing.py" "$@"
