#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
从当前 Chrome 打开的标签页里挑出 javlibrary / javbus 的详情页 URL，POST 到
服务端 /api/tasks/crawl/tabs 创建一个「按番号抓取磁力」的任务，再打开任务列表。

用法：
    python3 scripts/send_chrome_tabs.py            # 默认 POST 到 http://localhost:3000
    BASE=http://<server-ip>:3000 python3 scripts/send_chrome_tabs.py

首次运行如提示 osascript 权限超时（-1712）：
    打开「系统设置 → 隐私与安全性 → 自动化」，允许当前终端应用控制 Google Chrome，
    或直接在弹出的「想要控制 Chrome」对话框里点「允许」，然后重试。
"""
import json
import os
import subprocess
import sys
import urllib.request

BASE = os.environ.get("BASE", "http://localhost:3000").rstrip("/")


def read_chrome_tabs() -> list[str]:
    """用 AppleScript 枚举 Google Chrome 全部标签 URL，每行一个。"""
    script = (
        'tell application "Google Chrome"\n'
        'set output to ""\n'
        "repeat with w in windows\n"
        "    repeat with t in tabs of w\n"
        "        set output to output & (URL of t) & linefeed\n"
        "    end repeat\n"
        "end repeat\n"
        "return output\n"
        "end tell"
    )
    # 用交互壳避免 node/无路径时 osascript 找不到；stderr 全部拿到以识别 -1712
    try:
        proc = subprocess.run(
            ["osascript", "-e", script],
            capture_output=True,
            text=True,
            timeout=25,
        )
    except subprocess.TimeoutExpired:
        print("无法读取 Chrome 标签页：osascript 控制 Chrome 超时，很可能未授予「自动化」权限。")
        print("请打开「系统设置 → 隐私与安全性 → 自动化」，允许本终端/应用控制 Google Chrome；")
        print("或在弹出的「想要控制『Google Chrome』」对话框点「允许」，然后重试。")
        return []
    if proc.returncode != 0:
        err = proc.stderr or proc.stdout or ""
        print("无法读取 Chrome 标签页。")
        if "-1712" in err or "AppleEvent" in err or "自动化" in err or "assistive" in err.lower():
            print("  osascript 控制 Chrome 的自动化权限未授予或超时。")
            print("  请打开「系统设置 → 隐私与安全性 → 自动化」，允许本终端/应用控制 Google Chrome；")
            print("  或在弹出的「想要控制『Google Chrome』」对话框点「允许」，然后重试。")
            print(f"  原始错误：{err.strip()}")
        else:
            print(f"  原始错误：{err.strip()}")
        return []
    return [u for u in (proc.stdout or "").splitlines() if u.strip()]


def classify(url: str) -> str | None:
    """按 host 判断来源；javlibrary / javbus，否则返回 None。"""
    host = url.lower()
    if "javlibrary" in host:
        return "javlibrary"
    if "javbus" in host:
        return "javbus"
    return None


def main() -> int:
    tabs = read_chrome_tabs()
    if not tabs:
        return 1

    seen = set()
    items = []
    for u in tabs:
        key = u.rstrip("/")
        if key in seen:
            continue
        seen.add(key)
        src = classify(u)
        if src is None:
            continue
        items.append({"source": src, "url": u})

    print(f"共读取 {len(tabs)} 个标签页，识别到 {len(items)} 个 javlibrary/javbus 链接。")
    if not items:
        print("未发现 javlibrary / javbus 的标签页，无需创建任务。")
        return 0

    for it in items:
        print(f"  - [{it['source']}] {it['url']}")

    body = json.dumps({"items": items}).encode("utf-8")
    req = urllib.request.Request(
        f"{BASE}/api/tasks/crawl/tabs",
        data=body,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            result = json.loads(resp.read().decode("utf-8"))
    except Exception as ex:  # 网络/服务端错误
        print(f"POST 失败：{ex}")
        return 1

    task_id = result.get("taskId")
    print(f"任务已创建：{result.get('taskName', '')} (id={task_id})")
    if task_id:
        print(f"打开任务：{BASE}/crawler/tasks/{task_id}")
    return 0


if __name__ == "__main__":
    sys.exit(main())