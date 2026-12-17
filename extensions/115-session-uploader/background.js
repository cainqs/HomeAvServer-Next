// HomeAvServer 115 Session Uploader - MV3 service worker
// 通过 chrome.cookies 读取 115 的 HttpOnly 登录 Cookie，POST 到 HomeAvServer /api/d115/session。

const DEFAULTS = {
  serverUrl: 'http://127.0.0.1:3000',
  token: '',
  intervalMinutes: 30,
  enabled: true,
  lastResult: '',
  offlineEnabled: true,
  offlineIntervalMinutes: 1,
  offlineLast: '',
  showLocalBadges: true,
};

const COOKIE_URLS = [
  'https://115.com/',
  'https://webapi.115.com/',
  'https://passport.115.com/',
  'https://web.115.com/',
  'https://clouddownload.115.com/',
];

async function getSettings() {
  const stored = await chrome.storage.sync.get(DEFAULTS);
  return { ...DEFAULTS, ...stored };
}

async function collectCookies() {
  const map = new Map();
  const add = (cookies) => {
    for (const c of cookies || []) {
      if (c && c.name) map.set(c.name, c.value ?? '');
    }
  };
  try {
    add(await chrome.cookies.getAll({ domain: '115.com' }));
  } catch (e) { /* ignore */ }
  for (const url of COOKIE_URLS) {
    try {
      add(await chrome.cookies.getAll({ url }));
    } catch (e) {
      // 忽略单个 URL 查询失败
    }
  }
  return Array.from(map.entries())
    .map(([k, v]) => `${k}=${v}`)
    .join('; ');
}

async function uploadSession(reason) {
  const settings = await getSettings();
  if (!settings.enabled && reason === 'alarm') {
    return { ok: false, skipped: true, msg: '扩展已禁用自动上传' };
  }
  const cookie = await collectCookies();
  if (!cookie) {
    const msg = '未找到 115 Cookie：请在当前 Chrome 中打开并登录 https://115.com';
    await chrome.storage.local.set({ lastResult: `${new Date().toLocaleString()} · ${msg}`, lastOk: false });
    return { ok: false, msg };
  }
  const userAgent = navigator.userAgent || '';
  const base = (settings.serverUrl || DEFAULTS.serverUrl).trim().replace(/\/+$/, '');
  try {
    const headers = { 'Content-Type': 'application/json' };
    if (settings.token) headers['X-Auth-Token'] = settings.token;
    const resp = await fetch(`${base}/api/d115/session`, {
      method: 'POST',
      headers,
      body: JSON.stringify({ cookie, userAgent }),
    });
    const text = await resp.text();
    let data = null;
    try { data = JSON.parse(text); } catch (e) { /* ignore */ }
    const ok = resp.ok && data && data.ok !== false;
    const msg = ok
      ? `已上传（cookie ${cookie.length} 字符, ${new Date().toLocaleTimeString()}）`
      : `上传失败 HTTP ${resp.status}${data && data.msg ? '：' + data.msg : ''}`;
    await chrome.storage.local.set({ lastResult: msg, lastOk: ok });
    if (reason === 'manual') {
      notify(ok ? '115 登录态上传成功' : '115 登录态上传失败', msg);
    }
    return { ok, msg };
  } catch (e) {
    const msg = `无法连接服务器 ${base}：${e && e.message ? e.message : e}`;
    await chrome.storage.local.set({ lastResult: msg, lastOk: false });
    if (reason === 'manual') notify('115 登录态上传失败', msg);
    return { ok: false, msg };
  }
}

function notify(title, message) {
  try {
    chrome.notifications.create({
      type: 'basic',
      iconUrl: 'icons/icon128.png',
      title,
      message: message || '',
    });
  } catch (e) { /* ignore */ }
}

async function scheduleAlarm() {
  const settings = await getSettings();
  const minutes = Math.max(5, Number(settings.intervalMinutes) || 30);
  await chrome.alarms.clear('upload-session');
  await chrome.alarms.create('upload-session', { periodInMinutes: minutes });
  const offlineMinutes = Math.max(0.5, Number(settings.offlineIntervalMinutes) || 1);
  await chrome.alarms.clear('offline-poll');
  await chrome.alarms.create('offline-poll', { periodInMinutes: offlineMinutes });
}

function apiHeaders(settings, extra) {
  const headers = { 'Content-Type': 'application/json', ...(extra || {}) };
  if (settings.token) headers['X-Auth-Token'] = settings.token;
  return headers;
}

function serverBase(settings) {
  return (settings.serverUrl || DEFAULTS.serverUrl).trim().replace(/\/+$/, '');
}

function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

let offlinePolling = false;

async function findOrCreateCloudDownloadTab() {
  const tabs = await chrome.tabs.query({});
  let tab = (tabs || []).find((t) => {
    const u = t.url || '';
    return u.includes('115.com/storage/clouddownload') || u.includes('clouddownload.115.com');
  });
  if (!tab) {
    tab = await chrome.tabs.create({ url: 'https://115.com/storage/clouddownload', active: false });
    await waitTabComplete(tab.id, 30000);
  } else {
    await waitTabComplete(tab.id, 10000);
  }
  return tab;
}

async function waitTabComplete(tabId, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try {
      const tab = await chrome.tabs.get(tabId);
      if (tab && tab.status === 'complete') return true;
    } catch (e) { /* ignore */ }
    await sleep(500);
  }
  return false;
}

async function sendToCloudTab(tabId, message, attempts = 10) {
  let lastErr = '';
  let injected = false;
  try {
    await chrome.scripting.executeScript({ target: { tabId }, files: ['page-hook.js'], world: 'MAIN' });
  } catch (e) { /* ignore */ }
  for (let i = 0; i < attempts; i++) {
    try {
      const resp = await chrome.tabs.sendMessage(tabId, message);
      if (resp) return resp;
    } catch (e) {
      lastErr = e && e.message ? e.message : String(e);
      if (!injected && /Receiving end does not exist|Could not establish connection/i.test(lastErr)) {
        injected = true;
        try { await chrome.scripting.executeScript({ target: { tabId }, files: ['content.js'] }); } catch (ie) { /* ignore */ }
        await sleep(1200);
        continue;
      }
    }
    await sleep(1000);
  }
  return { ok: false, msg: `无法连接 115 云下载页面：${lastErr || '内容脚本未就绪'}` };
}

async function pollOfflineQueue(reason) {
  if (offlinePolling) return { ok: false, busy: true, msg: '正在处理中' };
  offlinePolling = true;
  try {
    const settings = await getSettings();
    if (!settings.offlineEnabled && reason !== 'manual') return { ok: true, skipped: true };
    const base = serverBase(settings);
    let claimResp;
    try {
      claimResp = await fetch(`${base}/api/d115/offline-add/claim`, {
        method: 'POST',
        headers: apiHeaders(settings),
        body: '{}',
      });
    } catch (e) {
      const msg = `无法连接服务器 ${base}：${e && e.message ? e.message : e}`;
      await chrome.storage.local.set({ offlineLast: msg });
      return { ok: false, msg };
    }
    let claimData = null;
    try { claimData = await claimResp.json(); } catch (e) { /* ignore */ }
    if (!claimResp.ok || !claimData || claimData.ok === false) {
      const msg = `拉取离线任务失败 HTTP ${claimResp.status}${claimData && claimData.msg ? '：' + claimData.msg : ''}`;
      await chrome.storage.local.set({ offlineLast: msg });
      return { ok: false, msg };
    }
    const batch = claimData.batch;
    if (!batch) {
      await chrome.storage.local.set({ offlineLast: `${new Date().toLocaleString()} · 队列为空` });
      return { ok: true, empty: true };
    }
    let result;
    try {
      const tab = await findOrCreateCloudDownloadTab();
      result = await sendToCloudTab(tab.id, { type: 'offlineAddBatch', batch });
      if (!result) result = { ok: false, msg: '115 页面未返回结果' };
    } catch (e) {
      result = { ok: false, msg: e && e.message ? e.message : String(e) };
    }
    const report = {
      batchId: batch.id,
      ok: !!result.ok,
      msg: result.msg || '',
      added: Number(result.added || 0),
    };
    try {
      await fetch(`${base}/api/d115/offline-add/result`, {
        method: 'POST',
        headers: apiHeaders(settings),
        body: JSON.stringify(report),
      });
    } catch (e) { /* ignore report network failure; batch remains processing */ }
    const summary = `${new Date().toLocaleString()} · 批次 ${batch.id}（${(batch.urls || []).length} 条）：${report.ok ? '成功' : '失败'} · ${report.msg}`;
    await chrome.storage.local.set({ offlineLast: summary });
    if (report.ok) notify('115 批量离线任务已提交', `批次 ${batch.id}：${report.msg}`);
    else notify('115 批量离线任务失败', `批次 ${batch.id}：${report.msg}`);
    return { ok: report.ok, batchId: batch.id, msg: report.msg, added: report.added };
  } finally {
    await cdpDetachAll();
    offlinePolling = false;
  }
}

const attachedDebugTabs = new Set();

async function cdpEnsureAttached(tabId) {
  if (!tabId) return false;
  if (attachedDebugTabs.has(tabId)) return true;
  try {
    await chrome.debugger.attach({ tabId }, '1.3');
    attachedDebugTabs.add(tabId);
    try { await chrome.debugger.sendCommand({ tabId }, 'Page.bringToFront'); } catch (e) { /* ignore */ }
    return true;
  } catch (e) {
    return false;
  }
}

async function cdpDetachAll() {
  for (const tabId of Array.from(attachedDebugTabs)) {
    try { await chrome.debugger.detach({ tabId }); } catch (e) { /* ignore */ }
    attachedDebugTabs.delete(tabId);
  }
}

async function cdpClickAt(tabId, x, y) {
  if (!(await cdpEnsureAttached(tabId))) return { ok: false, error: 'debugger attach failed' };
  try {
    await chrome.debugger.sendCommand({ tabId }, 'Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
    await chrome.debugger.sendCommand({ tabId }, 'Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', buttons: 1, clickCount: 1 });
    await sleep(60);
    await chrome.debugger.sendCommand({ tabId }, 'Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', buttons: 0, clickCount: 1 });
    return { ok: true };
  } catch (e) {
    return { ok: false, error: e && e.message ? e.message : String(e) };
  }
}

async function cdpInsertTextAt(tabId, text) {
  if (!(await cdpEnsureAttached(tabId))) return { ok: false, error: 'debugger attach failed' };
  try {
    await chrome.debugger.sendCommand({ tabId }, 'Input.insertText', { text: String(text || '') });
    return { ok: true };
  } catch (e) {
    return { ok: false, error: e && e.message ? e.message : String(e) };
  }
}

const localExistsCache = new Map();

async function queryLocalExists(codes) {
  const settings = await getSettings();
  const base = serverBase(settings);
  const valid = Array.from(new Set((codes || []).map((c) => String(c || '').trim()).filter(Boolean)));
  const now = Date.now();
  const result = [];
  const toQuery = [];
  for (const c of valid) {
    const cached = localExistsCache.get(c);
    if (cached && now - cached.at < 15000) result.push(cached.exists ? c : '');
    else toQuery.push(c);
  }
  for (let i = 0; i < toQuery.length; i += 200) {
    const chunk = toQuery.slice(i, i + 200);
    try {
      const resp = await fetch(`${base}/api/avfiles/local-exists`, {
        method: 'POST',
        headers: apiHeaders(settings),
        body: JSON.stringify({ codes: chunk }),
      });
      const data = await resp.json();
      const existing = new Set((data && data.existing ? data.existing : []).map((x) => String(x).toLowerCase()));
      for (const c of chunk) {
        const exists = existing.has(String(c).toLowerCase()) || (data && data.existing ? data.existing.some((x) => String(x).toLowerCase() === String(c).toLowerCase()) : false);
        localExistsCache.set(c, { exists, at: now });
        if (exists) result.push(c);
      }
    } catch (e) {
      for (const c of chunk) {
        const cached = localExistsCache.get(c);
        if (cached && cached.exists) result.push(c);
      }
    }
  }
  return { ok: true, existing: result.filter(Boolean) };
}

async function fetchCloudDownloadTasks() {
  try {
    const resp = await fetch('https://clouddownload.115.com/web/?ac=task_lists&page=1&page_size=200&stat=0&format=json', {
      credentials: 'include',
      cache: 'no-store',
    });
    const text = await resp.text();
    let data = null;
    try { data = JSON.parse(text); } catch (e) { /* ignore */ }
    return { ok: resp.ok, status: resp.status, data };
  } catch (e) {
    return { ok: false, error: e && e.message ? e.message : String(e) };
  }
}

async function fetchFolderFiles(cid) {
  try {
    const resp = await fetch(`https://webapi.115.com/files?aid=1&cid=${encodeURIComponent(cid)}&limit=100&offset=0&show_dir=1&format=json`, {
      credentials: 'include',
      cache: 'no-store',
    });
    const text = await resp.text();
    let data = null;
    try { data = JSON.parse(text); } catch (e) { /* ignore */ }
    return { ok: resp.ok, status: resp.status, data };
  } catch (e) {
    return { ok: false, error: e && e.message ? e.message : String(e) };
  }
}

chrome.runtime.onInstalled.addListener(async () => {
  await scheduleAlarm();
  await uploadSession('install');
  pollOfflineQueue('install');
});
chrome.runtime.onStartup.addListener(async () => {
  await scheduleAlarm();
  await uploadSession('startup');
  pollOfflineQueue('startup');
});
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === 'upload-session') uploadSession('alarm');
  if (alarm.name === 'offline-poll') pollOfflineQueue('alarm');
});
chrome.action.onClicked.addListener(async () => {
  await uploadSession('manual');
  await pollOfflineQueue('manual');
});
chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || !msg.type) return false;
  if (msg.type === 'uploadNow') {
    uploadSession('manual').then(sendResponse);
    return true;
  }
  if (msg.type === 'reschedule') {
    scheduleAlarm().then(() => sendResponse({ ok: true }));
    return true;
  }
  if (msg.type === 'getStatus') {
    chrome.storage.local.get(['lastResult', 'lastOk', 'offlineLast']).then((v) => sendResponse({ ok: true, ...v }));
    return true;
  }
  if (msg.type === 'pollOffline') {
    pollOfflineQueue('manual').then(sendResponse);
    return true;
  }
  if (msg.type === 'localExists') {
    queryLocalExists(msg.codes || []).then(sendResponse);
    return true;
  }
  if (msg.type === 'cloudTasks') {
    fetchCloudDownloadTasks().then(sendResponse);
    return true;
  }
  if (msg.type === 'folderFiles') {
    fetchFolderFiles(msg.cid).then(sendResponse);
    return true;
  }
  if (msg.type === 'cdpAttach') {
    const tabId = sender && sender.tab && sender.tab.id;
    cdpEnsureAttached(tabId).then((ok) => sendResponse({ ok }));
    return true;
  }
  if (msg.type === 'cdpClick') {
    const tabId = sender && sender.tab && sender.tab.id;
    cdpClickAt(tabId, msg.x, msg.y).then(sendResponse);
    return true;
  }
  if (msg.type === 'cdpInsertText') {
    const tabId = sender && sender.tab && sender.tab.id;
    cdpInsertTextAt(tabId, msg.text).then(sendResponse);
    return true;
  }
  if (msg.type === 'cdpDetach') {
    cdpDetachAll().then(() => sendResponse({ ok: true }));
    return true;
  }
  if (msg.type === 'reportDiag') {
    (async () => {
      try {
        const settings = await getSettings();
        const base = serverBase(settings);
        await fetch(`${base}/api/d115/diag`, {
          method: 'POST',
          headers: apiHeaders(settings),
          body: JSON.stringify(msg.data || {}),
        });
        sendResponse({ ok: true });
      } catch (e) { sendResponse({ ok: false }); }
    })();
    return true;
  }
  return false;
});
