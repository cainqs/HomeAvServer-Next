// HomeAvServer 115 Session Uploader - MV3 service worker
// 通过 chrome.cookies 读取 115 的 HttpOnly 登录 Cookie，POST 到 HomeAvServer /api/d115/session。

const DEFAULTS = {
  serverUrl: 'http://127.0.0.1:3000',
  token: '',
  intervalMinutes: 30,
  enabled: true,
  lastResult: '',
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
}

chrome.runtime.onInstalled.addListener(async () => {
  await scheduleAlarm();
  await uploadSession('install');
});
chrome.runtime.onStartup.addListener(async () => {
  await scheduleAlarm();
  await uploadSession('startup');
});
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === 'upload-session') uploadSession('alarm');
});
chrome.action.onClicked.addListener(() => uploadSession('manual'));
chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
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
    chrome.storage.local.get(['lastResult', 'lastOk']).then((v) => sendResponse({ ok: true, ...v }));
    return true;
  }
  return false;
});
