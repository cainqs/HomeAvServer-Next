#!/usr/bin/env python3
"""
cover-sync.py — 批量把 keep/fin 文件夹内视频的封面下载到本地同名 .jpg。

数据源：/tmp/videos-all.json（由 /api/Database/videos/all 拉全量 code->coverImage）。
命名：<视频名去扩展名>.jpg（与视频同名，保留磁盘 NFD 形式，Infuse 可自动配对）。
行为：跳过已存在且非空的 jpg；下载失败自动重试；并发下载。

用法：
  python3 scripts/cover-sync.py --dry-run           # 只统计，不下载
  python3 scripts/cover-sync.py --limit 20          # 只下前 20 个（测试）
  python3 scripts/cover-sync.py                     # 全量下载
"""
import os, re, json, sys, time, argparse, threading
from urllib.parse import urlparse
from concurrent.futures import ThreadPoolExecutor, as_completed
import requests

MNT = os.path.expanduser("~/mnt")
DRIVES = os.environ.get("DRIVES", "GHIJKLMNOP")
FOLDERS = ("keep", "fin")
CONCURRENCY = 16
API_JSON = "/tmp/videos-all.json"

video_exts = set("3g2 3gp 3gp2 3gpp amr amv asf avi bdmv bik d2v divx drc dsa dsm dss dsv evo f4v flc fli flic flv hdmov ifo ivf m1v m2p m2t m2ts m2v m4b m4p m4v mkv mp2v mp4 mp4v mpe mpeg mpg mpls mpv2 mpv4 mov mts ogm ogv pss pva qt ram ratdvd rm rmm rmvb roq rpm smil smk swf tp tpr ts vob vp6 webm wm wmp wmv".split())
code_re = re.compile(r'[A-Za-z]{2,6}-\d{3,5}')

def load_mapping():
    mapping = {}
    for v in json.load(open(API_JSON)):
        code = (v.get('code') or '').upper()
        cover = v.get('coverImage') or v.get('picUrl') or ''
        if code and cover:
            mapping[code] = cover
    return mapping

def collect_tasks(mapping):
    tasks = []
    for L in DRIVES:
        base = os.path.join(MNT, L)
        if not os.path.isdir(base):
            continue
        for fn in os.listdir(base):
            if fn.lower() not in FOLDERS:
                continue
            d = os.path.join(base, fn)
            if not os.path.isdir(d):
                continue
            try:
                entries = os.listdir(d)
            except Exception:
                continue
            for e in entries:
                if e.startswith('.'):
                    continue
                full = os.path.join(d, e)
                if not os.path.isfile(full):
                    continue
                ext = e.rsplit('.', 1)[-1].lower() if '.' in e else ''
                if ext not in video_exts:
                    continue
                m = code_re.search(e)
                code = m.group(0).upper() if m else ''
                if code not in mapping:
                    continue
                stem = e.rsplit('.', 1)[0]  # 去扩展名，保留 NFD
                jpg = os.path.join(d, stem + '.jpg')
                tasks.append((full, jpg, mapping[code]))
    return tasks

_tls = threading.local()

def get_session():
    s = getattr(_tls, 'session', None)
    if s is None:
        s = requests.Session()
        s.headers['User-Agent'] = 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0 Safari/537.36'
        _tls.session = s
    return s

def download(item):
    video, jpg, url = item
    if os.path.exists(jpg) and os.path.getsize(jpg) > 0:
        return ('skip', jpg)
    referer = ''
    try:
        p = urlparse(url)
        referer = f"{p.scheme}://{p.netloc}/"
    except Exception:
        pass
    s = get_session()
    for attempt in range(3):
        try:
            r = s.get(url, headers={'Referer': referer}, timeout=20)
            data = r.content
            if r.status_code != 200 or len(data) < 200:
                time.sleep(0.5 * (attempt + 1))
                continue
            tmp = jpg + '.part'
            with open(tmp, 'wb') as f:
                f.write(data)
            os.replace(tmp, jpg)
            return ('ok', jpg)
        except Exception:
            time.sleep(0.5 * (attempt + 1))
    return ('fail', url)

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dry-run', action='store_true')
    ap.add_argument('--limit', type=int, default=0)
    args = ap.parse_args()

    mapping = load_mapping()
    tasks = collect_tasks(mapping)
    print(f"任务总数: {len(tasks)}（视频 → 同名 .jpg）")

    if args.dry_run:
        for video, jpg, url in tasks[:10]:
            print(f"  {os.path.basename(video)} -> {os.path.basename(jpg)}")
        return

    if args.limit > 0:
        tasks = tasks[:args.limit]
        print(f"仅处理前 {len(tasks)} 个")

    stats = {'ok': 0, 'skip': 0, 'fail': 0}
    fails = []
    done = 0
    t0 = time.time()
    with ThreadPoolExecutor(max_workers=CONCURRENCY) as ex:
        futs = {ex.submit(download, t): t for t in tasks}
        for fut in as_completed(futs):
            status, val = fut.result()
            stats[status] += 1
            if status == 'fail':
                fails.append(val)
            done += 1
            if done % 500 == 0:
                el = time.time() - t0
                print(f"  进度 {done}/{len(tasks)}  ok={stats['ok']} skip={stats['skip']} fail={stats['fail']}  {el:.0f}s")

    el = time.time() - t0
    print(f"\n完成：成功 {stats['ok']}，跳过(已存在) {stats['skip']}，失败 {stats['fail']}，耗时 {el:.0f}s")
    if fails:
        with open('/tmp/cover-sync-fails.txt', 'w') as f:
            f.write('\n'.join(fails))
        print(f"失败 URL 已写 /tmp/cover-sync-fails.txt（{len(fails)} 条）")

if __name__ == '__main__':
    main()
