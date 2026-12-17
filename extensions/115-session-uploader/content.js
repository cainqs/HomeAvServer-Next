// HomeAvServer 115 批量离线下载内容脚本
// 运行在已登录的 clouddownload.115.com 页面中：按批次（多个磁力/HTTP 链接）操作 115 原生「添加云下载」对话框，
// 复用页面自己的签名与提交逻辑，不逆向 115 sign。

function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

function isVisible(el) {
  if (!el || !el.getBoundingClientRect) return false;
  const r = el.getBoundingClientRect();
  return r.width > 0 && r.height > 0;
}

function findClickableByText(text) {
  const all = Array.from(document.querySelectorAll('button,a,[role="button"],div,span,li'));
  const exact = all.filter((el) => (el.textContent || '').trim() === text && isVisible(el));
  let candidates = exact;
  if (candidates.length === 0) {
    candidates = all.filter((el) => {
      const t = (el.textContent || '').trim();
      return t.includes(text) && t.length <= text.length + 10 && isVisible(el);
    });
  }
  if (candidates.length === 0) return null;
  candidates.sort((a, b) => (a.textContent || '').length - (b.textContent || '').length);
  const el = candidates[0];
  return el.closest('button,a,[role="button"]') || el;
}

const ADD_TEXTS = ['添加云下载', '新建链接任务', '添加链接任务', '新建任务', '添加任务', '云下载', '链接任务'];

function clickElement(el) {
  if (!el) return false;
  try { el.scrollIntoView({ block: 'center', inline: 'center' }); } catch (e) { /* ignore */ }
  try { el.focus && el.focus(); } catch (e) { /* ignore */ }
  try {
    el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true }));
    el.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, view: window }));
    el.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, cancelable: true }));
    el.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true, view: window }));
  } catch (e) { /* ignore */ }
  try { el.click(); } catch (e) { /* ignore */ }
  return true;
}

let lastClickInfo = '';

function describeClickTarget(el) {
  if (!el) return 'null';
  try {
    const r = el.getBoundingClientRect();
    const cls = typeof el.className === 'string' ? el.className : '';
    return `<${el.tagName.toLowerCase()} class="${cls.slice(0, 80)}" rect=${Math.round(r.left)},${Math.round(r.top)},${Math.round(r.width)}x${Math.round(r.height)}>${(el.textContent || '').trim().slice(0, 30)}</...>`;
  } catch (e) { return '?'; }
}

async function clickElementTrusted(el) {
  if (!el) return false;
  lastClickInfo = describeClickTarget(el);
  try {
    el.scrollIntoView({ block: 'center', inline: 'center' });
  } catch (e) { /* ignore */ }
  await sleep(100);
  try {
    const r = el.getBoundingClientRect();
    const x = r.left + r.width / 2;
    const y = r.top + r.height / 2;
    const resp = await chrome.runtime.sendMessage({ type: 'cdpClick', x, y });
    if (resp && resp.ok) { lastClickInfo += ' via=cdp'; return true; }
    lastClickInfo += ` via=dom(cdp:${resp && resp.error ? resp.error : 'failed'})`;
  } catch (e) {
    lastClickInfo += ` via=dom(cdp-ex:${e && e.message ? e.message : e})`;
  }
  return clickElement(el);
}

function pageDiagnostics() {
  try {
    const parts = [`url=${location.href}`, `title=${document.title}`];
    const bodyText = (document.body && document.body.innerText ? document.body.innerText : '').replace(/\s+/g, ' ').trim().slice(0, 300);
    if (bodyText) parts.push(`页面文本=${bodyText}`);
    const all = Array.from(document.querySelectorAll('button,a,[role="button"],div,span,li'));
    const texts = [];
    for (const el of all) {
      if (!isVisible(el)) continue;
      const t = (el.textContent || '').replace(/\s+/g, ' ').trim();
      if (!t || t.length > 24) continue;
      if (!texts.includes(t)) texts.push(t);
      if (texts.length >= 40) break;
    }
    if (texts.length) parts.push(`可见文本=${texts.join(' | ')}`);
    return parts.join('；').slice(0, 900);
  } catch (e) { return ''; }
}

function clickByText(text) {
  const el = findClickableByText(text);
  if (!el) return false;
  try { el.scrollIntoView({ block: 'center', inline: 'center' }); } catch (e) { /* ignore */ }
  try { el.focus && el.focus(); } catch (e) { /* ignore */ }
  try {
    el.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, view: window }));
    el.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true, view: window }));
  } catch (e) { /* ignore */ }
  try { el.click(); } catch (e) { /* ignore */ }
  return true;
}

function findLinkInput() {
  const els = Array.from(document.querySelectorAll('textarea,input,[contenteditable="true"]'));
  const byPh = els.find((el) => {
    const ph = el.getAttribute('placeholder') || el.getAttribute('data-placeholder') || '';
    return (ph.includes('输入下载链接') || ph.includes('下载链接') || ph.includes('磁力') || ph.includes('链接')) && isVisible(el);
  });
  if (byPh) return byPh;
  return els.find((el) => el.tagName === 'TEXTAREA' && isVisible(el)) || null;
}

function setNativeValue(el, value) {
  try { el.focus(); } catch (e) { /* ignore */ }
  const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
  const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
  if (setter) setter.call(el, value);
  else el.value = value;
  try { el.dispatchEvent(new InputEvent('beforeinput', { bubbles: true, cancelable: true, inputType: 'insertText', data: value })); } catch (e) { /* ignore */ }
  try { el.dispatchEvent(new InputEvent('input', { bubbles: true, composed: true, inputType: 'insertText', data: value })); } catch (e) { el.dispatchEvent(new Event('input', { bubbles: true })); }
  try { el.dispatchEvent(new Event('change', { bubbles: true })); } catch (e) { /* ignore */ }
  try { el.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: ' ' })); } catch (e) { /* ignore */ }
}

function findDialogRoot(input) {
  let el = input ? input.parentElement : null;
  let fallback = null;
  for (let i = 0; i < 16 && el; i++) {
    const txt = el.innerText || '';
    const hasBt = txt.includes('添加BT任务');
    const hasStart = txt.includes('开始下载');
    if (hasBt && hasStart) return el; // 最低的、同时包含两个提交按钮的容器（通常是弹窗内容）
    if ((hasBt || hasStart) && !fallback) fallback = el;
    el = el.parentElement;
  }
  if (fallback) return fallback;
  // 兜底：找页面上同时包含「添加BT任务」与「开始下载」的最小可见元素
  try {
    const all = Array.from(document.querySelectorAll('div,section,form')).filter((x) => isVisible(x));
    let best = null;
    let bestLen = Infinity;
    for (const x of all) {
      const t = x.innerText || '';
      if (!t.includes('添加BT任务') || !t.includes('开始下载')) continue;
      if (t.length < bestLen) { bestLen = t.length; best = x; }
    }
    return best;
  } catch (e) { return null; }
}

function findClickableInRoot(root, text) {
  if (!root) return null;
  const all = Array.from(root.querySelectorAll('button,a,[role="button"],div,span'));
  let candidates = all.filter((el) => (el.textContent || '').trim() === text && isVisible(el));
  if (candidates.length === 0) {
    candidates = all.filter((el) => {
      const t = (el.textContent || '').trim();
      return t.includes(text) && t.length <= text.length + 10 && isVisible(el);
    });
  }
  if (candidates.length === 0) return null;
  candidates.sort((a, b) => (a.textContent || '').length - (b.textContent || '').length);
  return candidates[0].closest('button,a,[role="button"]') || candidates[0];
}

function describeButtons(root) {
  if (!root) return '';
  try {
    const els = Array.from(root.querySelectorAll('button,a,[role="button"]'));
    const seen = [];
    for (const el of els) {
      if (!isVisible(el)) continue;
      const t = (el.textContent || '').replace(/\s+/g, ' ').trim();
      if (!t || t.length > 30) continue;
      const item = `${t}${el.disabled ? '[disabled]' : ''}`;
      if (!seen.includes(item)) seen.push(item);
      if (seen.length >= 20) break;
    }
    return seen.join(' | ');
  } catch (e) { return ''; }
}

async function waitUntil(fn, timeoutMs, intervalMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    let v = false;
    try { v = fn(); } catch (e) { v = false; }
    if (v) return true;
    await sleep(intervalMs || 300);
  }
  return false;
}

function readNetRecords() {
  try {
    const raw = document.documentElement.getAttribute('data-homeav-115-net');
    if (!raw) return [];
    const arr = JSON.parse(raw);
    return Array.isArray(arr) ? arr : [];
  } catch (e) { return []; }
}

function parseNetBody(rec) {
  if (!rec || !rec.body) return null;
  try {
    const obj = JSON.parse(rec.body);
    const state = obj.state === true || obj.state === 1 || obj.state === '1';
    const msg = obj.msg || obj.message || obj.error || obj.errmsg || '';
    return { state, msg: String(msg || ''), raw: rec.body };
  } catch (e) {
    return null;
  }
}

function visibleDialogText() {
  try {
    const els = Array.from(document.querySelectorAll('[role="dialog"],[class*="dialog"],[class*="modal"],[class*="popup"],[class*="message"],[class*="toast"],[class*="tip"]'));
    const texts = [];
    for (const el of els) {
      if (!isVisible(el)) continue;
      const t = (el.innerText || '').replace(/\s+/g, ' ').trim();
      if (t) texts.push(t.slice(0, 200));
      if (texts.length >= 6) break;
    }
    return texts.join(' || ');
  } catch (e) { return ''; }
}

async function countTasks() {
  try {
    const resp = await fetch('https://clouddownload.115.com/web/?ac=task_lists&page=1&page_size=1&stat=0&format=json', {
      credentials: 'include',
      cache: 'no-store',
    });
    const j = await resp.json();
    if (j && j.state === false) return -1;
    if (j && typeof j.count === 'number') return j.count;
    if (j && typeof j.count === 'string' && /^\d+$/.test(j.count)) return Number(j.count);
    if (j && Array.isArray(j.tasks)) return j.tasks.length;
    return -1;
  } catch (e) {
    return -1;
  }
}

async function processBatch(batch) {
  const urls = ((batch && batch.urls) || []).map((u) => String(u || '').trim()).filter(Boolean);
  if (urls.length === 0) return { ok: false, msg: '批次内没有有效链接' };

  const before = await countTasks();

  // 1) 打开「添加云下载」对话框（兼容不同版本按钮文案），等待「输入下载链接」多行输入框出现
  let openedInput = findLinkInput();
  let clickedLabel = '';
  async function waitForLinkInput(ms) {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) {
      const inp = findLinkInput();
      if (inp) return inp;
      await sleep(250);
    }
    return null;
  }
  if (!openedInput) {
    // 先尝试通过 MAIN world 直接调用按钮的 React 点击处理器（+ 原生 click）
    try {
      document.documentElement.removeAttribute('data-homeav-open-result');
      document.dispatchEvent(new Event('homeav-115-open'));
      clickedLabel = 'main-open';
      openedInput = await waitForLinkInput(4000);
    } catch (e) { /* ignore */ }
  }
  if (!openedInput) {
    for (const label of ADD_TEXTS) {
      const btn = findClickableByText(label);
      if (!btn) continue;
      if (btn.closest('nav,aside,header,[class*="sidebar"],[class*="menu"]')) continue;
      clickedLabel = label;
      // 第一次：CDP 真实点击（会先 bringToFront）
      await clickElementTrusted(btn);
      openedInput = await waitForLinkInput(4000);
      if (openedInput) break;
      // 第二次：DOM 原生 click 兜底
      clickedLabel += '+dom';
      clickElement(btn);
      openedInput = await waitForLinkInput(3000);
      if (openedInput) break;
    }
  }
  if (!openedInput) {
    const diag = pageDiagnostics();
    let addCandidates = '';
    try {
      const els = Array.from(document.querySelectorAll('button,a,[role="button"],div,span')).filter((x) => isVisible(x) && (x.textContent || '').includes('添加云下载'));
      els.sort((a, b) => (a.textContent || '').length - (b.textContent || '').length);
      addCandidates = els.slice(0, 6).map(describeClickTarget).join(' ; ');
    } catch (e) { /* ignore */ }
    return {
      ok: false,
      msg: `未找到「添加云下载」等入口按钮${clickedLabel ? `（已点击「${clickedLabel}」但未出现输入框）` : ''}：115 云下载页 UI 可能已改版或页面未加载完成。mainOpen=${document.documentElement.getAttribute('data-homeav-open-result') || '无'}。点击=${lastClickInfo || '无'}。候选按钮=${addCandidates || '无'}。诊断：${diag}`,
    };
  }

  const input = openedInput;

  // 2) 一次填入全部链接（每行一个，115 会逐行解析）
  const joined = urls.join('\n');
  let inputValueLen = 0;
  // 2a) 先尝试真实 CDP 点击聚焦 + Input.insertText（受信任输入，最接近用户输入）
  try {
    await clickElementTrusted(input);
    await sleep(150);
    try { input.focus(); input.select(); } catch (e) { /* ignore */ }
    const ins = await chrome.runtime.sendMessage({ type: 'cdpInsertText', text: joined });
    await sleep(500);
    try { inputValueLen = String(input.value || '').length; } catch (e) { /* ignore */ }
    if (!ins || !ins.ok) inputValueLen = 0;
  } catch (e) { /* ignore */ }
  // 2b) CDP 不可用/未写入时回退 DOM 输入
  if (inputValueLen < joined.length * 0.8) {
    try { input.focus(); try { input.select(); } catch (e) { /* ignore */ } document.execCommand('insertText', false, joined); } catch (e) { /* ignore */ }
    await sleep(400);
    try { inputValueLen = String(input.value || '').length; } catch (e) { /* ignore */ }
    if (inputValueLen < joined.length * 0.8) {
      setNativeValue(input, joined);
      await sleep(800);
      try { inputValueLen = String(input.value || '').length; } catch (e) { /* ignore */ }
    } else {
      try { input.dispatchEvent(new InputEvent('input', { bubbles: true, composed: true, inputType: 'insertText', data: joined })); } catch (e) { /* ignore */ }
      try { input.dispatchEvent(new Event('change', { bubbles: true })); } catch (e) { /* ignore */ }
    }
  }
  const dialogRoot = findDialogRoot(input);
  const inputInfo = `input=${input.tagName} placeholder=${input.getAttribute('placeholder') || ''} 期望长度=${joined.length} 实际长度=${inputValueLen}`;
  if (inputValueLen < joined.length * 0.8) {
    return { ok: false, msg: `链接输入框未能写入内容（${inputInfo}），115 页面 UI 可能已改版` };
  }

  // 3) 提交并核验：优先「开始下载」；若未产生请求/无效果，再尝试「添加BT任务」等
  const submitStart = Date.now();
  const tried = [];
  let successMsg = '';
  let rejectedMsg = '';

  async function checkAfterClick(label) {
    tried.push(label);
    await sleep(2500);
    const recs = readNetRecords().filter((r) => r.at >= submitStart);
    const addRecs = recs.filter((r) => /add_task_urls|add_task|task_urls/i.test(r.url || ''));
    const last = addRecs.length ? addRecs[addRecs.length - 1] : null;
    const parsed = last ? parseNetBody(last) : null;
    if (parsed && parsed.state === false) {
      rejectedMsg = `115 返回失败：${parsed.msg || '未知错误'}（响应：${(parsed.raw || '').slice(0, 300)}）`;
      return 'rejected';
    }
    let after = await countTasks();
    for (let i = 0; i < 6 && before >= 0 && after >= 0 && after <= before && !(parsed && parsed.state); i++) {
      await sleep(1500);
      after = await countTasks();
    }
    if (before >= 0 && after > before) {
      successMsg = `已提交 ${urls.length} 个链接，云下载任务新增 ${after - before} 个（提交前 ${before}，提交后 ${after}）`;
      return 'ok';
    }
    if (parsed && parsed.state === true) {
      successMsg = `115 已接受提交（${urls.length} 个链接），任务数核验暂未变化（${before}→${after}）`;
      return 'ok';
    }
    if (last && !parsed) {
      // 有请求记录但不是 JSON（可能被重定向/HTML 错误页）
      rejectedMsg = `115 接口返回异常内容（HTTP ${last.status}）：${(last.body || '').slice(0, 300)}`;
      return 'rejected';
    }
    return 'noop';
  }

  const primaryButtons = ['开始下载', '添加BT任务', '开始任务', '确定', '提交'];
  let outcome = 'noop';
  for (const label of primaryButtons) {
    if (outcome !== 'noop') break;
    const scoped = findClickableInRoot(dialogRoot, label);
    const btn = scoped || findClickableByText(label);
    if (!btn) continue;
    await clickElementTrusted(btn);
    outcome = await checkAfterClick(label);
    if (outcome === 'ok') break;
    if (outcome === 'rejected') break;
    // 若对话框仍开着，继续尝试下一个按钮（例如先「添加BT任务」再「开始下载」）
    if (outcome === 'noop') await sleep(500);
  }
  // 尝试组合：先点「添加BT任务」后若没有发起请求，再点一次「开始下载」/「确定」
  if (outcome === 'noop' && tried.includes('添加BT任务')) {
    for (const label of ['开始下载', '确定', '提交']) {
      const scoped = findClickableInRoot(dialogRoot, label);
      const btn = scoped || findClickableByText(label);
      if (btn) {
        await clickElementTrusted(btn);
        outcome = await checkAfterClick(`${label}(BT后)`);
        if (outcome !== 'noop') break;
      }
    }
  }

  if (outcome === 'ok') return { ok: true, added: 0, msg: successMsg };
  if (outcome === 'rejected') return { ok: false, added: 0, msg: rejectedMsg };

  const hookActive = document.documentElement.getAttribute('data-homeav-115-hook') === '1';
  const recsAfter = readNetRecords().filter((r) => r.at >= submitStart);
  const netDiag = (hookActive ? 'hook=on；' : 'hook=off；') + (recsAfter.length
    ? recsAfter.slice(-5).map((r) => `${r.url} => HTTP ${r.status} ${(r.body || '').slice(0, 200)}`).join(' || ')
    : '未捕获到提交后的任何网络请求');
  const dlg = visibleDialogText();
  const inputNow = findLinkInput();
  return {
    ok: false,
    added: 0,
    msg: `提交未生效：云下载任务数未增加（提交前 ${before}）。${inputInfo}。弹窗按钮：${describeButtons(dialogRoot) || '无'}。已尝试按钮：${tried.join('、') || '无'}。网络：${netDiag}。弹窗文本：${dlg || '无'}。输入框${inputNow ? '仍存在' : '已关闭'}。提交诊断：${pageDiagnostics()}`,
  };
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || !msg.type) return false;
  if (msg.type === 'ping') {
    sendResponse({ ok: true, url: location.href });
    return false;
  }
  if (msg.type === 'offlineAddBatch') {
    processBatch(msg.batch)
      .then((res) => sendResponse(res))
      .catch((e) => sendResponse({ ok: false, msg: `处理异常：${e && e.message ? e.message : e}` }));
    return true;
  }
  return false;
});

/* ================= 云下载页：本地是否存在角标 ================= */
(function () {
  const BADGE_SELECTOR = '.homeav-local-badge';
  const STYLE_ID = 'homeav-local-badge-style';
  let badgeScanTimer = null;
  let badgeScanRunning = false;
  let badgeObserver = null;

  function isCloudDownloadPage() {
    const href = location.href || '';
    return href.includes('/storage/clouddownload') || href.includes('clouddownload.115.com');
  }

  function normalizeCodeForBadge(raw) {
    let s = String(raw || '').trim().toLowerCase();
    s = s.replace(/_/g, '-').replace(/[－—–]/g, '-').replace(/\s+/g, '-');
    s = s.replace(/-{2,}/g, '-').replace(/^-+|-+$/g, '');
    if (!s.includes('-')) {
      const m = s.match(/^(.+?[a-z])(\d.*)$/);
      if (m) s = `${m[1]}-${m[2]}`;
    }
    return s;
  }

  function extractCodesForBadge(text) {
    const out = [];
    const re = /([A-Za-z]{2,6})[-_ ]?(\d{3,5})/g;
    let m;
    while ((m = re.exec(text || '')) !== null) {
      const code = normalizeCodeForBadge(`${m[1]}-${m[2]}`);
      if (code && !out.includes(code)) out.push(code);
      if (out.length >= 3) break;
    }
    return out;
  }

  function ensureBadgeStyle() {
    if (document.getElementById(STYLE_ID)) return;
    const style = document.createElement('style');
    style.id = STYLE_ID;
    style.textContent = `
      .homeav-local-badge {
        display: inline-flex !important;
        align-items: center;
        margin-left: 6px;
        padding: 1px 6px;
        border-radius: 4px;
        font-size: 11px;
        line-height: 16px;
        font-weight: 600;
        color: #fff !important;
        white-space: nowrap;
        vertical-align: middle;
        pointer-events: auto;
        user-select: none;
      }
      .homeav-local-badge.exists { background: #16a34a; }
      .homeav-local-badge.missing { background: #64748b; }
    `;
    (document.head || document.documentElement).appendChild(style);
  }

  function removeAllLocalBadges() {
    document.querySelectorAll(BADGE_SELECTOR).forEach((el) => el.remove());
    document.querySelectorAll('[data-homeav-local-badge]').forEach((el) => el.removeAttribute('data-homeav-local-badge'));
  }

  function hasBadgeAfter(el) {
    try {
      let n = el && el.nextElementSibling;
      let steps = 0;
      while (n && steps < 3) {
        if (n.classList && n.classList.contains('homeav-local-badge')) return true;
        n = n.nextElementSibling;
        steps++;
      }
      return false;
    } catch (e) { return false; }
  }

  function findBadgeHost(el) {
    // 找可显示角标的行容器（不选整个列表：文本长度必须合理）
    let cur = el;
    for (let i = 0; i < 8 && cur && cur.parentElement; i++) {
      const p = cur.parentElement;
      const cls = typeof p.className === 'string' ? p.className : '';
      const role = p.getAttribute && p.getAttribute('role');
      const looksRow = p.tagName === 'TR' || p.tagName === 'LI' || role === 'row' || /(^|[-_ ])(row|item|task|list-item|file-item)($|[-_ ])/i.test(cls) || /row|item|task/i.test(cls);
      if (looksRow) {
        const len = (p.textContent || '').length;
        if (len > 0 && len < 1200) return p;
      }
      cur = p;
    }
    return el;
  }

  function addLocalBadge(target, exists, tip) {
    if (!target) return false;
    try {
      if (hasBadgeAfter(target)) return true;
      const badge = document.createElement('span');
      badge.className = `homeav-local-badge ${exists ? 'exists' : 'missing'}`;
      badge.setAttribute('data-homeav-badge', '1');
      badge.textContent = exists ? '本地已有' : '本地没有';
      if (tip) badge.title = tip;
      badge.style.cssText = [
        'display:inline-flex', 'align-items:center', 'margin-left:6px', 'padding:1px 6px',
        'border-radius:4px', 'font-size:11px', 'line-height:16px', 'font-weight:600',
        'color:#fff', 'white-space:nowrap', 'vertical-align:middle', 'user-select:none',
        'flex-shrink:0', 'position:relative', 'z-index:2147483647',
        'background:' + (exists ? '#16a34a' : '#64748b')
      ].join(';');
      const host = findBadgeHost(target);
      if (host && host !== target) {
        // 若行容器已有角标则跳过；否则追加到行尾，避免被文件名单元格 overflow hidden 裁掉
        if (host.querySelector(BADGE_SELECTOR)) return true;
        host.appendChild(badge);
      } else if (target.insertAdjacentElement) {
        target.insertAdjacentElement('afterend', badge);
      } else {
        (target.parentElement || target).appendChild(badge);
      }
      return true;
    } catch (e) { return false; }
  }

  function findFileBadgeTargets() {
    const out = [];
    if (!document.body) return out;
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    let node;
    while ((node = walker.nextNode())) {
      const text = (node.nodeValue || '').trim();
      if (!text || text.length > 300) continue;
      const parent = node.parentElement;
      if (!parent) continue;
      if (parent.closest('.homeav-local-badge,script,style,noscript,select,option,textarea')) continue;
      if (parent.closest('nav,header')) continue;
      if (!isVisible(parent)) continue;
      if (parent.getAttribute('data-homeav-badge-pending')) continue;
      if (hasBadgeAfter(parent)) continue;
      const hostForSkip = findBadgeHost(parent);
      if (hostForSkip && hostForSkip !== parent && hostForSkip.querySelector(BADGE_SELECTOR)) continue;
      const codes = extractCodesForBadge(text);
      if (codes.length === 0) continue;
      parent.setAttribute('data-homeav-badge-pending', '1');
      out.push({ el: parent, code: codes[0], tip: '番号：' + codes[0] });
    }
    return out;
  }

  function taskChildList(t) {
    if (!t || typeof t !== 'object') return null;
    for (const key of ['files', 'file_list', 'children', 'child', 'list', 'bt_files', 'filelist']) {
      const v = t[key];
      if (Array.isArray(v) && v.length > 0) return v;
    }
    return null;
  }

  function isFolderTask(t) {
    if (!t) return false;
    if (taskChildList(t)) return true;
    if (t.is_dir === true || t.is_folder === true) return true;
    const type = t.type;
    if (type === 1 || type === '1' || String(type).toLowerCase() === 'folder' || String(type).toLowerCase() === 'dir') return true;
    const name = String(t.name || '');
    if (name && !/\.[A-Za-z0-9]{2,5}$/.test(name) && !t.pick_code && !t.pc) return true;
    return false;
  }

  function normalizeChildEntry(x) {
    if (!x || typeof x !== 'object') return null;
    const name = String(x.name || x.n || x.file_name || x.filename || '').trim();
    if (!name) return null;
    const size = Number(x.size || x.file_size || x.s || 0) || 0;
    const isDir = x.is_dir === true || x.is_folder === true || x.type === 1 || x.type === '1' || String(x.type).toLowerCase() === 'folder' || String(x.type).toLowerCase() === 'dir';
    const cid = x.cid || x.file_id || x.fileid || x.id || '';
    return { name, size, isDir, cid: String(cid || '') };
  }

  async function findLargestFileInTask(t) {
    let rawChildren = taskChildList(t);
    if (!rawChildren) {
      const cid = t.cid || t.file_id || t.fileid || t.id;
      if (cid && String(cid) !== '0') {
        try {
          const resp = await chrome.runtime.sendMessage({ type: 'folderFiles', cid: String(cid) });
          const d = resp && resp.data;
          if (Array.isArray(d)) rawChildren = d;
          else if (d && Array.isArray(d.data)) rawChildren = d.data;
          else if (d && Array.isArray(d.list)) rawChildren = d.list;
        } catch (e) { /* ignore */ }
      }
    }
    const children = (rawChildren || []).map(normalizeChildEntry).filter(Boolean);
    if (children.length === 0) return null;

    // 若子项包含目录且可继续取一层文件列表，则拼接后比较大小
    const allFiles = [];
    for (const c of children) {
      if (c.isDir) {
        if (c.cid) {
          try {
            const resp = await chrome.runtime.sendMessage({ type: 'folderFiles', cid: c.cid });
            const d = resp && resp.data;
            const arr = Array.isArray(d) ? d : (d && (Array.isArray(d.data) ? d.data : (Array.isArray(d.list) ? d.list : [])));
            for (const x of arr.map(normalizeChildEntry).filter(Boolean)) {
              if (!x.isDir) allFiles.push(x);
            }
          } catch (e) { /* ignore */ }
        }
      } else {
        allFiles.push(c);
      }
    }
    const pool = allFiles.length > 0 ? allFiles : children.filter((c) => !c.isDir);
    if (pool.length === 0) return null;
    pool.sort((a, b) => b.size - a.size);
    const top = pool[0];
    // 如果最大文件不含番号，尝试从后续文件里找带番号的（仍按大小从大到小）
    const withCode = pool.find((f) => extractCodesForBadge(f.name).length > 0) || top;
    return withCode;
  }

  function findElementByTaskName(name) {
    if (!name) return null;
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    let node;
    let best = null;
    let bestLen = Infinity;
    while ((node = walker.nextNode())) {
      const text = node.nodeValue || '';
      if (!text.includes(name)) continue;
      const parent = node.parentElement;
      if (!parent || parent.closest('.homeav-local-badge,script,style,noscript,nav,header')) continue;
      if (!isVisible(parent)) continue;
      const len = (parent.textContent || '').length;
      if (len < bestLen) {
        bestLen = len;
        best = parent;
      }
    }
    return best;
  }

  async function findFolderBadgeTargets() {
    const out = [];
    let resp;
    try { resp = await chrome.runtime.sendMessage({ type: 'cloudTasks' }); } catch (e) { return out; }
    const data = resp && resp.data;
    const tasks = data && Array.isArray(data.tasks) ? data.tasks : [];
    for (const t of tasks.slice(0, 200)) {
      const name = String(t.name || '').trim();
      if (!name || !isFolderTask(t)) continue;
      const el = findElementByTaskName(name);
      if (!el) continue;
      if (el.getAttribute('data-homeav-badge-pending') || hasBadgeAfter(el)) continue;
      const largest = await findLargestFileInTask(t);
      if (!largest) continue;
      const codes = extractCodesForBadge(largest.name);
      if (codes.length === 0) continue;
      el.setAttribute('data-homeav-badge-pending', '1');
      out.push({
        el,
        code: codes[0],
        tip: `文件夹最大文件：${largest.name}（番号：${codes[0]}）`,
      });
    }
    return out;
  }

  async function scanLocalBadges() {
    if (badgeScanRunning) return;
    if (!isCloudDownloadPage()) {
      removeAllLocalBadges();
      return;
    }
    badgeScanRunning = true;
    try {
      let settings = { showLocalBadges: true };
      try { settings = await chrome.storage.sync.get({ showLocalBadges: true }); } catch (e) { /* ignore */ }
      if (settings.showLocalBadges === false) {
        removeAllLocalBadges();
        return;
      }
      ensureBadgeStyle();
      const fileTargets = findFileBadgeTargets();
      let folderTargets = [];
      try { folderTargets = await findFolderBadgeTargets(); } catch (e) { /* ignore */ }
      const targets = [...fileTargets, ...folderTargets];
      if (targets.length === 0) {
        const diag = {
          at: new Date().toLocaleTimeString(),
          url: location.href,
          fileTargets: 0,
          folderTargets: 0,
          addedCount: 0,
          badgeInDom: document.querySelectorAll(BADGE_SELECTOR).length,
          pageText: (document.body && document.body.innerText ? document.body.innerText : '').replace(/\s+/g, ' ').trim().slice(0, 500),
        };
        try { chrome.storage.local.set({ badgeDiag: JSON.stringify(diag) }); } catch (e) { /* ignore */ }
        try { chrome.runtime.sendMessage({ type: 'reportDiag', data: { kind: 'badge', ...diag } }); } catch (e) { /* ignore */ }
        return;
      }
      const codes = Array.from(new Set(targets.map((t) => t.code).filter(Boolean)));
      let resp = null;
      try { resp = await chrome.runtime.sendMessage({ type: 'localExists', codes }); } catch (e) { resp = null; }
      if (!resp || resp.ok === false) {
        for (const t of targets) { try { t.el.removeAttribute('data-homeav-badge-pending'); } catch (e) { /* ignore */ } }
        return;
      }
      const existing = new Set((resp.existing || []).map((x) => normalizeCodeForBadge(x)));
      let addedCount = 0;
      for (const t of targets) {
        const exists = existing.has(t.code);
        if (addLocalBadge(t.el, exists, t.tip)) addedCount++;
        try { t.el.removeAttribute('data-homeav-badge-pending'); } catch (e) { /* ignore */ }
      }
      try {
        const sample = targets[0] ? (() => {
          try {
            const host = findBadgeHost(targets[0].el);
            return {
              target: describeClickTarget(targets[0].el),
              host: describeClickTarget(host),
              hostText: (host && host.textContent ? host.textContent.trim().slice(0, 80) : ''),
              badgeInDom: document.querySelectorAll(BADGE_SELECTOR).length,
            };
          } catch (e) { return null; }
        })() : null;
        const diag = {
          kind: 'badge',
          at: new Date().toLocaleTimeString(),
          url: location.href,
          fileTargets: fileTargets.length,
          folderTargets: folderTargets.length,
          addedCount,
          badgeInDom: document.querySelectorAll(BADGE_SELECTOR).length,
          codes: codes.slice(0, 10),
          existing: Array.from(existing).slice(0, 10),
          sample,
        };
        chrome.storage.local.set({ badgeDiag: JSON.stringify(diag) });
        chrome.runtime.sendMessage({ type: 'reportDiag', data: diag });
      } catch (e) { /* ignore */ }
    } finally {
      badgeScanRunning = false;
    }
  }

  function scheduleBadgeScan(delay) {
    if (badgeScanTimer) return;
    badgeScanTimer = setTimeout(() => {
      badgeScanTimer = null;
      scanLocalBadges().catch(() => {});
    }, delay == null ? 700 : delay);
  }

  function startLocalBadges() {
    if (badgeObserver) return;
    badgeObserver = new MutationObserver(() => {
      if (!isCloudDownloadPage()) return;
      scheduleBadgeScan(800);
    });
    try {
      badgeObserver.observe(document.documentElement || document.body, { childList: true, subtree: true });
    } catch (e) { /* ignore */ }
    try {
      chrome.storage.onChanged.addListener((changes, area) => {
        if (area === 'sync' && changes.showLocalBadges) {
          removeAllLocalBadges();
          scheduleBadgeScan(100);
        }
      });
    } catch (e) { /* ignore */ }
    scheduleBadgeScan(500);
    setInterval(() => {
      if (!isCloudDownloadPage()) return;
      scheduleBadgeScan(300);
    }, 8000);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', startLocalBadges, { once: true });
  } else {
    startLocalBadges();
  }
})();
