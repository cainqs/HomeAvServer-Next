#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
本地无审查模型 日→中 字幕翻译器（Ollama 本地端点）v3

输入: seg.txt —— 每行 "时间\t日文"
输出: zh.srt —— 重新连号，纯呻吟/叹词段整段丢弃

v3 改进（2026-12-15）：
  - 每批做覆盖校验：模型漏译/返回占位「…」的段号，进入下一轮重试补译（最多 MAX_ROUNDS 轮，逐轮缩小），
    最后残留的再用单段兜底翻译；不再静默丢句。
  - 解析鲁棒：接受 "编号<TAB>中文"、"编号. 中文"、"编号、中文"、"编号: 中文" 及字面 \\t。
  - Prompt 重写：AV 口语字幕风格、直白不软化、逐条编号齐全、禁止 DROP/「…」占位；
    术语表与（清洗后的）风格参考全量注入（原只取前 20 组）。
  - 纯呻吟过滤仍为确定性后置过滤（只看译文），模型不决定删不删。
"""
import json, re, sys, time, urllib.request

MODEL = "avsub:qwen2.5-14b"
URL = "http://127.0.0.1:11434/api/chat"
CHUNK = 30
TEMPERATURE = 0.3
MAX_ROUNDS = 4

SYSTEM = """你是专业的日文字幕→简体中文译者，专长日本成人影片（AV）的口语字幕翻译。严格遵守：

1. 逐条翻译输入给出的「编号: 日文」。输出格式必须为「编号\t译文」，一条一行，编号从 1 到 N 与输入一一对应、不得缺失、不得合并、不得拆分、不得改编号，不得输出任何解释或多余内容。
2. 语体是 AV 字幕口语：自然、直白、短句，贴合人物语气（命令、羞辱、挑逗、求饶、撒娇、喘息等）。不要翻译腔、不要书面语，别把台词译成说明书。
3. 敏感词、性器官、性行为用语照实直译（按下方术语表），绝不回避、不软化、不代称。
4. 纯呻吟/拟声（只有 あ/ん/う/ひゃ/はぁ 之类、没有实词）也要照实译成中文拟声词（啊、嗯、哈啊……）；绝对不要输出 DROP，也不要用「…」占位。有实词的必须翻译，哪怕句子破碎。
5. 保持敬语/命令语气：お願い→求求你，ほら→来，続けろ→继续，もっと→再快点（见术语表）。
6. 听不清/碎词按最合理语义译出，不要跳过。
"""

# 对齐噪音较大的风格样例（译文与原文不符）——不注入 prompt
BAD_STYLE = {
    "そうですね", "見てる、見てる、見てる", "気持ち良くない?", "何があるの?",
    "おなり", "下がる", "そうげ", "思ってます", "カメラ見ろ", "舌出していく",
}

TIMEOUT = 180
BATCH_MAX_TOKENS = 1600
SINGLE_MAX_TOKENS = 300

class ChatError(RuntimeError):
    pass

def chat(msgs, max_tokens=BATCH_MAX_TOKENS):
    payload = {
        "model": MODEL, "messages": msgs, "stream": False, "think": False,
        "options": {
            "temperature": TEMPERATURE, "num_ctx": 8192,
            "num_predict": max_tokens, "repeat_penalty": 1.12, "repeat_last_n": 64,
        },
    }
    last = None
    for attempt in range(2):
        try:
            req = urllib.request.Request(URL, data=json.dumps(payload).encode(),
                                         headers={"Content-Type": "application/json"})
            with urllib.request.urlopen(req, timeout=TIMEOUT) as r:
                return json.load(r)["message"]["content"]
        except Exception as e:
            last = e
            msg = f"{type(e).__name__}: {e}"
            print(f"  [attempt {attempt+1}/2] {msg}", file=sys.stderr)
            # 超时/跑飞时不原样重试同一批，交给上层拆分批次
            if "timed out" in msg.lower() or "timeout" in msg.lower() or isinstance(e, TimeoutError):
                break
            if attempt == 0:
                time.sleep(2)
    raise ChatError(f"ollama 调用失败: {last}")

def is_pure_moan(txt):
    t = txt
    for ch in "啊嗯呜哦嘶呀あぁうゔんいぃえぇおぉひゃはっ。、～ー-—~·…！!　 ":
        t = t.replace(ch, "")
    return t == ""

def parse_reply(out, n):
    """解析模型输出 → {1..n: 译文}。占位/丢弃行不收，留待下轮重试。"""
    res = {}
    for raw in out.splitlines():
        line = raw.replace("<TAB>", "\t").replace("\\t", "\t").strip()
        if not line:
            continue
        m = re.match(r"^(\d+)\s*[\t.．、:：)）]?\s*(.*)$", line)
        if not m:
            continue
        idx = int(m.group(1))
        txt = m.group(2).strip()
        if not (1 <= idx <= n) or not txt:
            continue
        if txt in ("<DROP>", "…", "...", "。。。", "···", "。。。"):
            continue
        res[idx] = txt
    return res

def build_system(terms_ref, style_ref):
    sys_prompt = SYSTEM
    if terms_ref:
        try:
            d = json.load(open(terms_ref, encoding="utf-8"))
            tlist = "\n".join(f"  {k} → {v}" for k, v in d.items())
            sys_prompt += f"\n\n## 硬性术语表（以下日文必须用给定中文译，不要变体）：\n{tlist}"
            print(f"已加载术语表 {len(d)} 条", file=sys.stderr)
        except Exception as e:
            print(f"术语表加载失败({e})，忽略", file=sys.stderr)
    if style_ref:
        try:
            pairs = json.load(open(style_ref, encoding="utf-8"))
            pairs = [p for p in pairs if p[0] not in BAD_STYLE]
            ref = "\n".join(f"  日文| {j}  →  中文| {z}" for j, z in pairs)
            sys_prompt += ("\n\n## 风格参考（人工字幕高质量样例，务必模仿其语体、自然度、敬语与粗鄙语分寸）\n"
                           f"以下 {len(pairs)} 组为同系列人工翻译对照，遇到相似表达参照它的措辞：\n{ref}")
            print(f"已加载风格参考 {len(pairs)} 组（已剔除错位样例）", file=sys.stderr)
        except Exception as e:
            print(f"风格参考加载失败({e})，忽略", file=sys.stderr)
    return sys_prompt

def _translate_subset(sys_prompt, items, raw_sink, tag, depth=0):
    """items: [(局部下标, 日文)] -> ({局部下标: 译文}, 仍缺下标列表)。异常时自动拆半重试。"""
    got = {}
    pending = list(items)
    for rnd in range(MAX_ROUNDS):
        if not pending:
            break
        user = (f"逐条翻译以下 {len(pending)} 条日文，输出恰好 {len(pending)} 行「编号\t中文」：\n"
                + "\n".join(f"{j+1}: {item[1]}" for j, item in enumerate(pending)))
        max_tokens = min(BATCH_MAX_TOKENS, max(400, 160 * len(pending)))
        try:
            out = chat([{"role": "system", "content": sys_prompt},
                        {"role": "user", "content": user}], max_tokens=max_tokens)
        except ChatError as e:
            print(f"    [{tag}] round {rnd+1}: {e}", file=sys.stderr)
            if len(pending) > 1 and depth < 3:
                mid = len(pending) // 2
                print(f"    [{tag}] 拆分为 {mid} + {len(pending)-mid} 段重试…", file=sys.stderr)
                g1, m1 = _translate_subset(sys_prompt, pending[:mid], raw_sink, tag + ".a", depth + 1)
                g2, m2 = _translate_subset(sys_prompt, pending[mid:], raw_sink, tag + ".b", depth + 1)
                got.update(g1); got.update(g2)
                return got, m1 + m2
            if len(pending) == 1:
                # 单段失败交给 translate_one 兜底；若还失败由主循环抛出
                return got, [pending[0][0]]
            raise
        if raw_sink:
            raw_sink.write(f"--- {tag} round {rnd+1} ({len(pending)} lines) ---\n{out}\n")
        parsed = parse_reply(out, len(pending))
        for j, item in enumerate(pending):
            t = parsed.get(j + 1)
            if t:
                got[item[0]] = t
        pending = [item for item in pending if item[0] not in got]
        if not pending:
            break
        # 模型可能跑飞/格式完全不对：覆盖过低时拆半而不是原样重试
        if len(pending) > 1 and len(parsed) < len(items) * 0.3 and depth < 3:
            print(f"    [{tag}] round {rnd+1}: 输出解析覆盖过低（{len(parsed)}/{len(pending)}），拆半重试…", file=sys.stderr)
            mid = len(pending) // 2
            g1, m1 = _translate_subset(sys_prompt, pending[:mid], raw_sink, tag + ".a", depth + 1)
            g2, m2 = _translate_subset(sys_prompt, pending[mid:], raw_sink, tag + ".b", depth + 1)
            got.update(g1); got.update(g2)
            pending = m1 + m2
            break
        print(f"    [{tag}] round {rnd+1}: 还缺 {len(pending)} 段，重试…", file=sys.stderr)
        time.sleep(0.3)
    return got, [item[0] for item in pending]


def translate_batch(sys_prompt, chunk, raw_sink, tag):
    """翻译一组 (time, jp)；返回 ({局部下标: 译文}, 仍缺失的局部下标列表)。"""
    items = list(enumerate(item[1] for item in chunk))
    got, miss = _translate_subset(sys_prompt, items, raw_sink, tag, 0)
    return got, miss

def translate_one(jp):
    """单段兜底翻译：只回一行中文。"""
    out = chat([
        {"role": "system", "content": "你是AV字幕口语的日中译者，直白不软化，只输出简体中文译文，不要编号、不要解释。"},
        {"role": "user", "content": f"翻译这句日文（AV字幕口语，只输出中文）：\n{jp}"},
    ], max_tokens=SINGLE_MAX_TOKENS)
    out = out.strip().splitlines()
    t = out[0].strip() if out else ""
    t = re.sub(r"^\d+\s*[\t.．、:：)）]?\s*", "", t).strip()
    if t in ("…", "...", "。。。", "···", ""):
        return ""
    return t

def main():
    args = sys.argv[1:]
    style_ref = None
    terms_ref = None
    if "--style-ref" in args:
        j = args.index("--style-ref")
        style_ref = args[j + 1]
        del args[j:j + 2]
    if "--terms" in args:
        j = args.index("--terms")
        terms_ref = args[j + 1]
        del args[j:j + 2]
    seg_file, out_file = args[0], args[1]
    sys_prompt = build_system(terms_ref, style_ref)

    segs = []
    for line in open(seg_file, encoding="utf-8"):
        line = line.rstrip("\n")
        if not line.strip():
            continue
        t, _, s = line.partition("\t")
        if s:
            segs.append((t, s))
    print(f"输入段数: {len(segs)}", file=sys.stderr)

    picked = {}
    missing_all = []
    raw_sink = open(out_file + ".raw", "a", encoding="utf-8")
    try:
        total_batches = (len(segs) + CHUNK - 1) // CHUNK
        for b, i in enumerate(range(0, len(segs), CHUNK), 1):
            chunk = segs[i:i + CHUNK]
            got, miss = translate_batch(sys_prompt, chunk, raw_sink, f"batch {b}/{total_batches}")
            # 单段兜底：仍缺的逐条再试一次
            for k in list(miss):
                t = translate_one(chunk[k][1])
                if t:
                    got[k] = t
            for k, txt in got.items():
                if is_pure_moan(txt):
                    continue
                picked[i + k] = txt
            missed = [i + k + 1 for k in miss if k not in got]
            missing_all += missed
            print(f"  [batch {b}/{total_batches}] 输入 {len(chunk)} 段，本轮补全 {len(got)}，仍缺 {len(missed)}", file=sys.stderr)
            time.sleep(0.2)
    finally:
        raw_sink.close()

    zh_lines = [(segs[gi][0], txt) for gi, txt in picked.items()]
    zh_lines.sort(key=lambda x: x[0])
    with open(out_file, "w", encoding="utf-8") as f:
        for n, (t, txt) in enumerate(zh_lines, 1):
            f.write(f"{n}\n{t}\n{txt}\n\n")
    print(f"输出段数: {len(zh_lines)} / 输入段数: {len(segs)} -> {out_file}", file=sys.stderr)
    if missing_all:
        print(f"⚠️ 仍缺 {len(missing_all)} 段（段号: {missing_all[:50]}）", file=sys.stderr)

if __name__ == "__main__":
    main()
