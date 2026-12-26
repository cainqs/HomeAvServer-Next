#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
recrawl_missing.py — 补爬缺失元数据（独立脚本，不经过运行中的 server）。

直接从 PostgreSQL 读取信息不全的 AV（缺演员/标题/片型/发行日期/封面等），
逐个用 FlareSolverr 通过已存的 javlibrary url 重新抓详情页，
把能解析到的缺失字段写回 DB；没爬到页面就跳过，能拿到什么就补什么。

提速设计：
  - 每个 worker 独占一个 FlareSolverr session —— 第一次请求解 Cloudflare 验证，
    之后同一 session 免验证（~13s → ~1-2.5s/条）。
  - 多个 worker 并发（--workers，默认 4）。
  - --mode direct（默认）：先用 session 的 cookie 直连（~1s/条），被拦/失败
    回退 FlareSolverr session；--mode fs：全部走 FlareSolverr（最稳，稍慢）。
  - 页面被拦（IP ban / Cloudflare）自动重试 --ban-retries（默认 15）次，期间线性退避；
    重试耗尽仍被拦就标记跳过（等 retry-days 再来），并先等 --ban-cooldown（默认 60s）
    再取下一条，给 ban 解除留时间。

避免重复浪费：
  - 每次成功抓到页面（哪怕补不出东西）都会写 videos.last_crawl_attempt = now()；
    选择时跳过最近 --retry-days（默认 30）天内已尝试过的记录，避免无解记录每次都被重爬。
    被拦且重试耗尽的记录同样标记（本轮"过"，等 retry-days 后再来）；
    只有网络/服务错误的 failed 不标记，留给下一轮立即重试。

本地优先（默认）：
  - 启动时读 Redis playTabFileItems_v2（server 扫描出的本地 AV 清单，元素含 Code 字段）
    得到本地 code 集合；默认只处理「本地有文件」且缺资料的记录（约 2 万条），
    而不是全库 40 万。清单缺失/读取失败时报错（可用 --all 降级为全部）。
  - --all：本地优先处理完后，继续处理非本地（本地先进队列，按 code 匹配排序在前）。
  - --no-local：完全不用本地清单，回到旧行为（全库）。
  - --local-file <json>：用本地 JSON 文件代替 Redis（数组元素为 {"Code": ...} 或字符串）。
  - Redis 来源优先级：--redis <host:port> < 环境变量 RECRAWL_REDIS
    < ~/Library/Application Support/HomeAvServer/config/appsettings.json 的 Crawler:RedisConnection。

配置优先级（低→高）：
  ~/Library/Application Support/HomeAvServer/config/appsettings.json 的 Crawler: 段（部署机默认） < 环境变量 < 命令行参数

环境变量：
  PGHOST / PGPORT / PGUSER / PGPASSWORD / PGDATABASE
  RECRAWL_REDIS（本地清单的 Redis 地址 host:port，默认取 Crawler.RedisConnection）
  FLARESOLVERR_URL（默认 http://127.0.0.1:9099/v1）
  RECRAWL_DELAY（每次请求后的小停顿秒数，默认 0.2）
  RECRAWL_RETRY_DAYS（已尝试记录的跳过天数，默认 30）
  RECRAWL_BAN_RETRIES（页面被拦时的重试次数，默认 15）
  RECRAWL_BAN_COOLDOWN（一条记录被拦重试耗尽后，等待秒数再取下一条，默认 60）

用法：
  python3 scripts/recrawl_missing.py                 # 默认：只补本地有的 AV
  python3 scripts/recrawl_missing.py --all           # 本地优先，然后补完全部
  python3 scripts/recrawl_missing.py --no-local      # 不用本地清单，全库（旧行为）
  python3 scripts/recrawl_missing.py 200             # 只补前 200 条（本地优先取前 200）
  python3 scripts/recrawl_missing.py --local-file local.json  # 用文件代替 Redis
  python3 scripts/recrawl_missing.py 200 --workers 8 # 加大并发
  python3 scripts/recrawl_missing.py 200 --mode fs   # 全部走 FlareSolverr（更稳）
  python3 scripts/recrawl_missing.py --retry-days 7  # 7 天内试过的跳过
  python3 scripts/recrawl_missing.py --dry-run       # 只列出目标，不爬不改库
"""

import argparse
import json
import os
import queue
import re
import sys
import threading
import time
from datetime import datetime

import psycopg2
import requests
from bs4 import BeautifulSoup

DEFAULT_FLARESOLVERR_URL = "http://127.0.0.1:9099/v1"
DEFAULT_DELAY = 0.2
DEFAULT_WORKERS = 4
DEPLOY_APPSETTINGS = os.path.expanduser("~/Library/Application Support/HomeAvServer/config/appsettings.json")
BASE_URL = "https://www.javlibrary.com/cn"

# 直连被 Cloudflare / 站点拦截时的特征（与 C# 原逻辑一致）
BLOCK_MARKERS = ("IP is banned", "Access denied", "Checking your browser",
                 "ray ID", "Cloudflare")


# ---------------------------------------------------------------- 配置

def _load_deployment_config():
    """从部署机 appsettings.json 读取 Crawler: 段（存在才读，文件不在就返回空）。"""
    try:
        with open(DEPLOY_APPSETTINGS, "r", encoding="utf-8") as f:
            crawler = json.load(f).get("Crawler", {})
        return {
            "host": crawler.get("DbHost", ""),
            "port": crawler.get("DbPort", 9097),
            "user": crawler.get("DbUsername", ""),
            "password": crawler.get("DbPassword", ""),
            "database": crawler.get("DbDatabase", "javlibrary"),
            "redis_connection": crawler.get("RedisConnection", ""),
        }
    except (OSError, ValueError):
        return {}


def _resolve_config(args):
    dep = _load_deployment_config()

    host = args.db_host or os.environ.get("PGHOST", "") or dep.get("host", "")
    port = args.db_port or int(os.environ.get("PGPORT", dep.get("port", 9097)))
    user = args.db_user or os.environ.get("PGUSER", "") or dep.get("user", "")
    password = args.db_pass or os.environ.get("PGPASSWORD", "") or dep.get("password", "")
    database = args.db_name or os.environ.get("PGDATABASE", "") or dep.get("database", "javlibrary")
    flaresolverr = args.flaresolverr or os.environ.get("FLARESOLVERR_URL", DEFAULT_FLARESOLVERR_URL)
    delay = args.delay if args.delay is not None else float(os.environ.get("RECRAWL_DELAY", DEFAULT_DELAY))
    workers = args.workers if args.workers else DEFAULT_WORKERS
    mode = args.mode or "direct"
    retry_days = args.retry_days if args.retry_days is not None else int(os.environ.get("RECRAWL_RETRY_DAYS", 30))
    ban_retries = args.ban_retries if args.ban_retries is not None else int(os.environ.get("RECRAWL_BAN_RETRIES", 15))
    ban_cooldown = args.ban_cooldown if args.ban_cooldown is not None else int(os.environ.get("RECRAWL_BAN_COOLDOWN", 60))
    redis_conn = (args.redis or os.environ.get("RECRAWL_REDIS", "")
                  or dep.get("redis_connection", "") or f"{host}:9098")

    if not (host and user and password):
        print("错误：缺少数据库连接信息。请设置环境变量 PGHOST/PGUSER/PGPASSWORD，")
        print(f"或在 {DEPLOY_APPSETTINGS} 的 Crawler: 段配置。", file=sys.stderr)
        sys.exit(1)

    return {
        "host": host, "port": port, "user": user,
        "password": password, "database": database,
        "flaresolverr": flaresolverr, "delay": delay,
        "workers": max(1, workers), "mode": mode, "retry_days": retry_days,
        "ban_retries": max(1, ban_retries), "ban_cooldown": max(0, ban_cooldown),
        "redis_conn": redis_conn, "local_file": args.local_file,
    }


# ---------------------------------------------------------------- 数据库

def connect(cfg):
    conn = psycopg2.connect(
        host=cfg["host"], port=cfg["port"], user=cfg["user"],
        password=cfg["password"], dbname=cfg["database"],
    )
    conn.autocommit = False
    return conn


def ensure_schema(conn):
    """保证 last_crawl_attempt 列存在（幂等，与 C# DatabaseService 的迁移风格一致）。"""
    with conn.cursor() as cur:
        cur.execute("ALTER TABLE videos ADD COLUMN IF NOT EXISTS last_crawl_attempt TIMESTAMP")
    conn.commit()


MISSING_WHERE = """
v.url IS NOT NULL AND v.url != ''
  AND (v.site IS NULL OR v.site = 0)
  AND v.url ILIKE '%%javlibrary%%'
  AND (
        v.actors IS NULL OR v.actors = '[""]'::jsonb
     OR (jsonb_typeof(v.actors) = 'array' AND jsonb_array_length(v.actors) = 0)
     OR v.title IS NULL OR v.title = ''
     OR v.genres IS NULL OR (jsonb_typeof(v.genres) = 'array' AND jsonb_array_length(v.genres) = 0)
     OR v.release_date IS NULL
     OR v.cover_image IS NULL OR v.cover_image = ''
     OR v.director IS NULL OR v.director = ''
     OR v.publisher IS NULL OR v.publisher = ''
     OR v.studio IS NULL OR v.studio = ''
     OR v.av_length IS NULL
  )
  AND (v.last_crawl_attempt IS NULL
       OR v.last_crawl_attempt < NOW() - make_interval(days => %s))
"""


def _query_missing(conn, limit, retry_days, join_clause="", extra_where=""):
    sql = (f"SELECT v.id, v.url, v.code FROM videos v {join_clause} "
           f"WHERE {MISSING_WHERE} {extra_where} ORDER BY v.id")
    params = [retry_days]
    if limit > 0:
        sql += " LIMIT %s"
        params.append(limit)
    with conn.cursor() as cur:
        cur.execute(sql, params)
        return cur.fetchall()


def load_local_codes(cfg):
    """读取本地 AV code 集合：优先 --local-file，否则从 Redis playTabFileItems_v2 读。

    返回规范化（大写去空格）code 的 set；任何原因读不到都抛 ValueError，
    由 main 决定报错退出还是降级为无优先级全量。
    """
    if cfg.get("local_file"):
        with open(cfg["local_file"], encoding="utf-8") as f:
            data = json.load(f)
    else:
        try:
            import redis as redislib
        except ImportError:
            raise ValueError(
                "缺少 redis 依赖：python3 -m pip install --user --break-system-packages redis")
        host, _, port = cfg["redis_conn"].partition(":")
        r = redislib.Redis(host=host, port=int(port or 6379), socket_timeout=10)
        raw = r.get("playTabFileItems_v2")
        if not raw:
            raise ValueError(
                f"Redis {cfg['redis_conn']} 里没有 playTabFileItems_v2（本地清单）。"
                f"请确认 server 已扫描过本地文件，或改用 --local-file 指定清单文件。")
        data = json.loads(raw)

    codes = set()
    for it in data:
        c = it.get("Code") if isinstance(it, dict) else it
        c = (c or "").strip().upper()
        if c:
            codes.add(c)
    if not codes:
        raise ValueError("本地清单里没有可用的 Code 字段")
    return codes


def _ensure_local_table(conn, codes):
    """建会话级临时表 tmp_recrawl_local(code)，供选择时按 code 匹配本地 AV。"""
    with conn.cursor() as cur:
        cur.execute("CREATE TEMP TABLE IF NOT EXISTS tmp_recrawl_local (code text PRIMARY KEY)")
        cur.execute("DELETE FROM tmp_recrawl_local")
        lst = sorted(codes)
        for i in range(0, len(lst), 5000):
            cur.executemany("INSERT INTO tmp_recrawl_local (code) VALUES (%s) ON CONFLICT DO NOTHING",
                            [(c,) for c in lst[i:i + 5000]])
    conn.commit()


def find_missing(conn, limit, retry_days, local_codes=None, include_remote=True):
    """选择缺资料记录，返回 (rows, n_local, n_remote)。

    local_codes 为空 → 全库选择（旧行为），n_remote=None。
    否则：先选本地 code 命中的（本地优先），include_remote=True 时再用非本地补足 limit。
    """
    if not local_codes:
        return _query_missing(conn, limit, retry_days), 0, None

    _ensure_local_table(conn, local_codes)
    local_rows = _query_missing(
        conn, limit if limit > 0 else 0, retry_days,
        join_clause="INNER JOIN tmp_recrawl_local t ON UPPER(TRIM(v.code)) = t.code")
    if not include_remote:
        return local_rows, len(local_rows), 0

    remaining = (limit - len(local_rows)) if limit > 0 else 0
    if limit > 0 and remaining <= 0:
        return local_rows, len(local_rows), 0
    remote_rows = _query_missing(
        conn, remaining if remaining > 0 else 0, retry_days,
        extra_where="AND NOT EXISTS (SELECT 1 FROM tmp_recrawl_local t WHERE t.code = UPPER(TRIM(v.code)))")
    return local_rows + remote_rows, len(local_rows), len(remote_rows)


def _is_empty_list(jsonb_value):
    if jsonb_value is None:
        return True
    if not isinstance(jsonb_value, list):
        return False
    return len(jsonb_value) == 0 or jsonb_value == [""]


def get_video_fields(conn, video_id):
    """读当前行各字段，供「只补缺失」判断。"""
    with conn.cursor() as cur:
        cur.execute(
            """SELECT code, title, actors, director, publisher, studio, series,
                      release_date, genres, cover_image, sample_images, av_length
               FROM videos WHERE id = %s""", (video_id,))
        row = cur.fetchone()
        if row is None:
            return None
        return {
            "code": row[0], "title": row[1], "actors": row[2],
            "director": row[3], "publisher": row[4], "studio": row[5],
            "series": row[6], "release_date": row[7], "genres": row[8],
            "cover_image": row[9], "sample_images": row[10], "av_length": row[11],
        }


def update_video(conn, video_id, parsed):
    """只把「DB 里为空/缺失、且解析到了」的字段写回。返回被补上的字段名列表。"""
    existing = get_video_fields(conn, video_id)
    if existing is None:
        return []

    sets = []
    params = []
    changed = []

    def fill(col, parsed_val, missing):
        if missing and parsed_val not in (None, ""):
            sets.append(f"{col} = %s")
            params.append(parsed_val)
            changed.append(col)

    fill("code", parsed.get("code"), not existing["code"])
    fill("title", parsed.get("title"), not existing["title"])
    fill("director", parsed.get("director"), not existing["director"])
    fill("publisher", parsed.get("publisher"), not existing["publisher"])
    fill("studio", parsed.get("studio"), not existing["studio"])
    fill("series", parsed.get("series"), not existing["series"])
    fill("release_date", parsed.get("release_date"), existing["release_date"] is None)
    fill("cover_image", parsed.get("cover_image"), not existing["cover_image"])
    fill("av_length", parsed.get("av_length"), existing["av_length"] is None)
    fill("actors", json.dumps(parsed.get("actors", []), ensure_ascii=False),
         _is_empty_list(existing["actors"]) and parsed.get("actors"))
    fill("genres", json.dumps(parsed.get("genres", []), ensure_ascii=False),
         _is_empty_list(existing["genres"]) and parsed.get("genres"))
    fill("sample_images", json.dumps(parsed.get("sample_images", []), ensure_ascii=False),
         _is_empty_list(existing["sample_images"]) and parsed.get("sample_images"))

    if not sets:
        return []

    sets.append("updated_at = CURRENT_TIMESTAMP")
    params.append(video_id)
    with conn.cursor() as cur:
        cur.execute(f"UPDATE videos SET {', '.join(sets)} WHERE id = %s", params)

    # 演员/片型联动：只在字段被补上时同步 junction + 计数
    if "actors" in changed:
        _sync_actors(conn, video_id, parsed.get("actors", []))
    if "genres" in changed:
        _sync_genres(conn, video_id, parsed.get("genres", []))

    return changed


def _sync_actors(conn, video_id, actors):
    with conn.cursor() as cur:
        affected = []
        for name in actors:
            if not name:
                continue
            cur.execute("INSERT INTO actors (name) VALUES (%s) ON CONFLICT (name) DO NOTHING", (name,))
            cur.execute("SELECT id FROM actors WHERE name = %s", (name,))
            actor_id = cur.fetchone()[0]
            cur.execute("INSERT INTO video_actors (video_id, actor_id) VALUES (%s, %s) ON CONFLICT DO NOTHING",
                        (video_id, actor_id))
            affected.append(actor_id)
        if affected:
            cur.execute("""UPDATE actors a SET video_count =
                           (SELECT COUNT(*) FROM video_actors va WHERE va.actor_id = a.id)
                           WHERE a.id = ANY(%s)""", (affected,))


def _sync_genres(conn, video_id, genres):
    with conn.cursor() as cur:
        affected = []
        for name in genres:
            if not name:
                continue
            cur.execute("INSERT INTO genres (name) VALUES (%s) ON CONFLICT (name) DO NOTHING", (name,))
            cur.execute("SELECT id FROM genres WHERE name = %s", (name,))
            genre_id = cur.fetchone()[0]
            cur.execute("INSERT INTO video_genres (video_id, genre_id) VALUES (%s, %s) ON CONFLICT DO NOTHING",
                        (video_id, genre_id))
            affected.append(genre_id)
        if affected:
            cur.execute("""UPDATE genres g SET video_count =
                           (SELECT COUNT(*) FROM video_genres vg WHERE vg.genre_id = g.id)
                           WHERE g.id = ANY(%s)""", (affected,))


# ---------------------------------------------------------------- FlareSolverr worker

def _is_blocked(html):
    return any(m in html for m in BLOCK_MARKERS)


class Worker:
    """每个 worker 独占一个 FlareSolverr session + 一个 DB 连接（psycopg2 非线程安全）。"""

    def __init__(self, cfg, index):
        self.cfg = cfg
        self.index = index
        self.session = f"recrawl-{index}"
        self.cookies = None
        self.ua = None

    # -- 抓取入口 --
    def fetch(self, url):
        """返回 (status, html)。status: ok=真实页面 / blocked=被拦且重试耗尽 / failed=网络或服务错误。"""
        if self.cfg["mode"] == "direct" and self.cookies:
            html = self._fetch_direct(url)
            if html:
                return "ok", html
        return self._fetch_flaresolverr(url)

    # -- 直连（快，~1s；拿不到就回退 FlareSolverr） --
    def _fetch_direct(self, url):
        try:
            r = requests.get(url, cookies=self.cookies, timeout=30, headers={
                "User-Agent": self.ua,
                "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
                "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
            })
            html = r.text
            if r.status_code != 200 or _is_blocked(html) or not html.strip():
                return None
            return html
        except requests.RequestException:
            return None

    # -- FlareSolverr session（解验证 / 兜底） --
    def _fetch_flaresolverr(self, url):
        """FlareSolverr session 抓取；页面被拦（IP ban/Cloudflare）时重试 ban_retries 次，线性退避。"""
        body = {"cmd": "request.get", "url": url, "maxTimeout": 60000,
                "session": self.session}
        saw_blocked = False
        for attempt in range(1, self.cfg["ban_retries"] + 1):
            try:
                resp = requests.post(self.cfg["flaresolverr"], json=body, timeout=120)
                data = resp.json()
                if data.get("status") != "ok":
                    print(f"    [w{self.index}] FlareSolverr 状态异常: {data.get('message', 'unknown')}")
                    time.sleep(1 * attempt)
                    continue
                sol = data.get("solution") or {}
                cookies = sol.get("cookies")
                if cookies:
                    self.cookies = {c["name"]: c["value"] for c in cookies}
                if sol.get("userAgent"):
                    self.ua = sol["userAgent"]
                html = sol.get("response") or ""
                if _is_blocked(html):
                    saw_blocked = True
                    print(f"    [w{self.index}] 页面被拦 {attempt}/{self.cfg['ban_retries']}: {url[-20:]}")
                    time.sleep(2 * attempt)   # 线性退避，等 ban 解除
                    continue
                if html:
                    return "ok", html
            except (requests.RequestException, ValueError) as e:
                print(f"    [w{self.index}] FlareSolverr 第 {attempt} 次失败: {e}")
            time.sleep(1 * attempt)
        return ("blocked", None) if saw_blocked else ("failed", None)

    def destroy(self):
        try:
            requests.post(self.cfg["flaresolverr"],
                          json={"cmd": "sessions.destroy", "session": self.session}, timeout=10)
        except requests.RequestException:
            pass


# ---------------------------------------------------------------- 解析

def _absolutize(src):
    if not src:
        return ""
    src = src.strip()
    if src.startswith("http"):
        return src
    if src.startswith("//"):
        return "https:" + src
    if src.startswith("/"):
        return "https://www.javlibrary.com" + src
    return f"{BASE_URL}/{src}"


def _first(soup, selectors):
    for sel in selectors:
        node = soup.select_one(sel)
        if node is not None:
            return node
    return None


def _link_text(soup, selectors):
    node = _first(soup, selectors)
    return node.get_text(strip=True) if node else ""


def _parse_date(text):
    text = (text or "").strip()
    for fmt in ("%Y-%m-%d", "%Y/%m/%d", "%Y.%m.%d", "%d-%m-%Y", "%d/%m/%Y", "%m/%d/%Y"):
        try:
            return datetime.strptime(text, fmt).date()
        except ValueError:
            continue
    return None


def _parse_length(text):
    """'120分钟' / '2hr 00min' / '120 min' → 分钟数；解析不出返回 None。"""
    m = re.search(r"(\d+)\s*(?:分钟|min(?:utes)?)", text, re.IGNORECASE)
    if m:
        return int(m.group(1))
    m = re.search(r"(\d+)\s*(?:小时|hr)", text, re.IGNORECASE)
    if m:
        hours = int(m.group(1))
        m2 = re.search(r"(\d+)\s*(?:分钟|min)", text, re.IGNORECASE)
        return hours * 60 + (int(m2.group(1)) if m2 else 0)
    return None


def parse_detail(html, url):
    """解析 JavLibrary 详情页。无结果页返回 None；能取到什么字段就给什么。"""
    soup = BeautifulSoup(html, "html.parser")
    if soup.select_one("div.no-result"):
        return None

    parsed = {}

    id_node = _first(soup, ["#video_id td.text"])
    if id_node is not None:
        parsed["code"] = id_node.get_text(strip=True)
    if not parsed.get("code"):
        m = re.search(r"[a-zA-Z]+-\d+", url, re.IGNORECASE)
        if m:
            parsed["code"] = m.group(0).upper()

    title_node = _first(soup, ["h3.post-title", "#video_title", ".video-title", "h2.title"])
    if title_node is not None:
        parsed["title"] = re.sub(r"\s*订正", "", title_node.get_text()).strip()

    cover_node = _first(soup, ["#video_jacket img", ".jacket img"])
    if cover_node is not None:
        parsed["cover_image"] = _absolutize(cover_node.get("src", ""))

    date_node = _first(soup, ["#video_date td.text", "#video_release td.text", "#video_date span.date", "span.date"])
    if date_node is not None:
        d = _parse_date(date_node.get_text())
        if d:
            parsed["release_date"] = d.isoformat()

    director = _link_text(soup, ["#video_director a", "div.director a", "span.director a"])
    if director:
        parsed["director"] = director

    publisher = _link_text(soup, ["#video_maker a", "div.maker a", "span.maker a"])
    if publisher:
        parsed["publisher"] = publisher

    studio = _link_text(soup, ["#video_label a", "div.label a", "span.label a"])
    if studio:
        parsed["studio"] = studio

    series = _link_text(soup, ["#video_series a", "div.series a", "span.series a"])
    if series:
        parsed["series"] = series

    length_node = _first(soup, ["#video_length", "#video_length span.text", "span.length"])
    if length_node is not None:
        mins = _parse_length(length_node.get_text())
        if mins:
            parsed["av_length"] = mins

    genre_nodes = _first(soup, ["#video_genres", "div.genre", "span.genre"])
    if genre_nodes is not None:
        genres = [a.get_text(strip=True) for a in genre_nodes.select("a") if a.get_text(strip=True)]
        if genres:
            parsed["genres"] = genres

    cast_node = _first(soup, ["#video_cast", "span.cast", "div.cast"])
    if cast_node is not None:
        actors = [a.get_text(strip=True) for a in cast_node.select("a") if a.get_text(strip=True)]
        if actors:
            parsed["actors"] = actors

    samples = [img.get("src", "") for img in soup.select(".sample-image img")]
    samples = [_absolutize(s) for s in samples if s.strip()]
    if samples:
        parsed["sample_images"] = samples

    if not parsed:
        return None
    return parsed


# ---------------------------------------------------------------- 并行主流程

def _mark_attempted(conn, video_id):
    with conn.cursor() as cur:
        cur.execute("UPDATE videos SET last_crawl_attempt = CURRENT_TIMESTAMP WHERE id = %s", (video_id,))


def _process_one(item, worker, conn):
    """抓 + 解析 + 写库。返回 (status, fields) ；任何未预期异常都按 failed 处理。

    - updated / nochange：成功拿到页面（无论是否补出字段）→ 写 last_crawl_attempt
    - blocked：页面被拦，重试 ban_retries 次仍被拦 → 也写 last_crawl_attempt（本轮"过"，等 retry-days 再来）
    - failed：完全没拿到页面（网络 / FlareSolverr 错误，或页面是 no-result）→ 不写标记，留给下一轮重试
    - skipped：url 不是 javlibrary
    """
    video_id, url, code = item
    if not url or "javlibrary" not in url.lower():
        return "skipped", []
    status, html = worker.fetch(url)
    if status == "blocked":
        _mark_attempted(conn, video_id)
        conn.commit()
        return "blocked", []
    if status != "ok" or not html:
        return "failed", []
    parsed = parse_detail(html, url)
    if parsed is None:
        _mark_attempted(conn, video_id)
        conn.commit()
        return "failed", []
    changed = update_video(conn, video_id, parsed)
    _mark_attempted(conn, video_id)
    conn.commit()
    return ("updated" if changed else "nochange"), changed


def main():
    parser = argparse.ArgumentParser(description="补爬缺失元数据（FlareSolverr + PostgreSQL 直连，并发）")
    parser.add_argument("limit", nargs="?", type=int, default=0, help="只处理前 N 条；默认 0=全部")
    parser.add_argument("--workers", type=int, default=0, help=f"并发数（默认 {DEFAULT_WORKERS}）")
    parser.add_argument("--mode", choices=["direct", "fs"], default=None,
                        help="direct=先用 session cookie 直连+FlareSolverr 兜底（默认，最快）；fs=全部走 FlareSolverr（最稳）")
    parser.add_argument("--dry-run", action="store_true", help="只列出目标，不爬取不改库")
    parser.add_argument("--retry-days", type=int, default=None,
                        help="已尝试过的记录跳过天数（默认 30，可用 RECRAWL_RETRY_DAYS）")
    parser.add_argument("--ban-retries", type=int, default=None,
                        help="页面被拦（IP ban/Cloudflare）时的重试次数（默认 15）")
    parser.add_argument("--ban-cooldown", type=int, default=None,
                        help="一条记录被拦重试耗尽后，等待秒数再取下一条（默认 60）")
    parser.add_argument("--delay", type=float, default=None, help="每次请求后小停顿秒数（默认 0.2）")
    parser.add_argument("--flaresolverr", default=None, help="FlareSolverr 地址（默认 127.0.0.1:9099/v1）")
    parser.add_argument("--all", action="store_true",
                        help="本地优先处理完后，继续处理非本地；默认只处理本地有的 AV")
    parser.add_argument("--no-local", action="store_true",
                        help="不用本地清单（Redis/文件），全库选择（旧行为）")
    parser.add_argument("--local-file", default=None,
                        help="本地 AV 清单 JSON 文件（数组元素为 {\"Code\": ...} 或字符串），代替 Redis")
    parser.add_argument("--redis", default=None, help="本地清单的 Redis 地址 host:port（默认取 Crawler.RedisConnection）")
    parser.add_argument("--db-host", default=None)
    parser.add_argument("--db-port", type=int, default=None)
    parser.add_argument("--db-user", default=None)
    parser.add_argument("--db-pass", default=None)
    parser.add_argument("--db-name", default=None)
    args = parser.parse_args()

    cfg = _resolve_config(args)
    print(f"== 数据库 {cfg['host']}:{cfg['port']}/{cfg['database']} (用户 {cfg['user']})")
    print(f"== FlareSolverr {cfg['flaresolverr']} | mode={cfg['mode']} | workers={cfg['workers']} | "
          f"间隔 {cfg['delay']}s | retry={cfg['retry_days']}d | ban重试={cfg['ban_retries']}次 | "
          f"ban间隔={cfg['ban_cooldown']}s | limit={args.limit}")

    # 本地清单：默认只处理本地有的 AV；--all 本地优先再补全；--no-local 全库（旧行为）
    local_codes = None
    include_remote = True
    if not args.no_local:
        try:
            local_codes = load_local_codes(cfg)
            include_remote = args.all
            print(f"== 本地 AV code: {len(local_codes)} 个（来源 "
                  + (f"文件 {cfg['local_file']}" if cfg["local_file"]
                     else f"Redis {cfg['redis_conn']} playTabFileItems_v2") + "）")
        except ValueError as e:
            if args.local_file or not args.all:
                print(f"== 错误: {e}", file=sys.stderr)
                if not args.local_file:
                    print("==   加 --all 可忽略清单继续全量，或 --local-file 指定清单文件",
                          file=sys.stderr)
                sys.exit(1)
            print(f"== 警告: {e}\n== 降级为无优先级全量处理")
    scope_desc = "仅本地" if local_codes and not include_remote else \
                 ("本地优先" if local_codes else "全库(无优先级)")
    print(f"== 范围: {scope_desc}" + ("；--all 可继续补非本地" if local_codes and not include_remote else ""))

    conn = connect(cfg)
    try:
        ensure_schema(conn)
        missing, n_local, n_remote = find_missing(conn, args.limit, cfg["retry_days"],
                                                  local_codes, include_remote)
        scope_tail = ""
        if local_codes:
            scope_tail = f"（本地 {n_local}" + (f"，非本地 {n_remote}" if include_remote else "") + "）"
        print(f"== 找到 {len(missing)} 条信息不全的记录{scope_tail}"
              + ("（dry-run，不爬取）" if args.dry_run else ""))

        if args.dry_run:
            for video_id, url, code in missing[:50]:
                print(f"  id={video_id} code={code} url={url}")
            if len(missing) > 50:
                print(f"  ... 共 {len(missing)} 条（只展示前 50）")
            return
    finally:
        conn.close()

    # 并行：每 worker 一个线程 + 一个 FlareSolverr session + 一个 DB 连接
    work = queue.Queue()
    for item in missing:
        work.put(item)

    counts = {"updated": 0, "failed": 0, "skipped": 0, "nochange": 0, "blocked": 0}
    lock = threading.Lock()
    start = time.time()

    def run_worker(index):
        worker = Worker(cfg, index)
        db = connect(cfg)
        try:
            while True:
                try:
                    item = work.get_nowait()
                except queue.Empty:
                    return
                try:
                    status, fields = _process_one(item, worker, db)
                except Exception as e:
                    status, fields = "failed", []
                    print(f"    [w{index}] 异常 {e}")
                with lock:
                    counts[status] += 1
                    done = sum(counts.values())
                if status == "blocked":
                    print(f"[w{index}] 被拦跳过 id={item[0]} code={item[2]} ({done}/{len(missing)})")
                    time.sleep(cfg["ban_cooldown"])   # 等 ban 解除再取下一条
                elif status == "updated":
                    print(f"[w{index}] 补全 {counts['updated']} 条 id={item[0]} code={item[2]}"
                          f" ({done}/{len(missing)}) 字段: {', '.join(fields)}")
                elif status == "failed":
                    print(f"[w{index}] 失败 id={item[0]} code={item[2]} ({done}/{len(missing)})")
                elif status == "skipped":
                    print(f"[w{index}] 跳过 id={item[0]} code={item[2]}：url 不是 javlibrary")
                else:
                    print(f"[w{index}] 无可补 id={item[0]} code={item[2]} ({done}/{len(missing)})")
                time.sleep(cfg["delay"])
        finally:
            db.close()
            worker.destroy()

    threads = [threading.Thread(target=run_worker, args=(i,), daemon=True)
               for i in range(cfg["workers"])]
    for t in threads:
        t.start()
    try:
        for t in threads:
            t.join()
    except KeyboardInterrupt:
        print("\n== 收到中断，等待在途任务结束（已提交的保留） ==")
        raise SystemExit(130)

    elapsed = time.time() - start
    print(f"== 完成: 共 {len(missing)}，补全 {counts['updated']}，失败/无结果 {counts['failed']}，"
          f"跳过 {counts['skipped']}，无可补 {counts['nochange']}，被拦跳过 {counts['blocked']}，"
          f"耗时 {elapsed:.1f}s （{elapsed / max(1, len(missing)):.1f}s/条）")


if __name__ == "__main__":
    main()
