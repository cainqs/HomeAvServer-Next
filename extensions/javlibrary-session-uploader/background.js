// HomeAvServer JavLibrary Session Uploader - MV3 service worker
// 读取正常 Chrome 的 .javlibrary.com Cookie，上传到 HomeAvServer /api/javlibrary/session。
// 不读取页面 DOM、不注入脚本；会话缺失时只创建一个 active:false 的后台标签刷新一次。

const DEFAULTS = {
  serverUrl: 'http://127.0.0.1:3000',
  token: '',
  intervalMinutes: 5,
  enabled: true,
  autoRefresh: true,
  closeAfterRefresh: true,
  lastResult: '',
  lastOk: null,
  lastAt: '',
};

const UPLOAD_ALARM = 'javlibrary-session-upload';
const CHECK_ALARM = 'javlibrary-session-check';
const JAVLIB_URL = 'https://www.javlibrary.com/cn/';
const JAVLIB_COOKIE_URLS = [
  'https://www.javlibrary.com/',
  'https://javlibrary.com/',
];
// Chrome 的新版 Cloudflare 站点可能把 cf_clearance 写成 CHIPS 分区 Cookie；
// getAll 不带 partitionKey 时不会返回分区 Cookie，必须按 topLevelSite 再查一遍。
const JAVLIB_PARTITION_KEYS = [
  { topLevelSite: 'https://javlibrary.com' },
  { topLevelSite: 'https://www.javlibrary.com' },
];
let refreshPromise = null;
let cookieUploadTimer = null;

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function errorText(e) {
  return e && e.message ? e.message : String(e);
}

async function getSettings() {
  const stored = await chrome.storage.sync.get(DEFAULTS);
  return { ...DEFAULTS, ...stored };
}

function serverBase(settings) {
  return (settings.serverUrl || DEFAULTS.serverUrl).trim().replace(/\/+$/, '');
}

function apiHeaders(settings) {
  const headers = { 'Content-Type': 'application/json' };
  if (settings.token) headers['X-Auth-Token'] = settings.token;
  return headers;
}

async function saveResult(ok, msg) {
  await chrome.storage.local.set({
    lastResult: msg,
    lastOk: !!ok,
    lastAt: new Date().toISOString(),
  });
}

function notify(title, message) {
  try {
    chrome.notifications.create({
      type: 'basic',
      iconUrl: 'icons/icon128.png',
      title,
      message: message || '',
    });
  } catch (_) {
    // notifications 权限不可用时静默忽略
  }
}

async function collectCookies() {
  const byName = new Map();
  const add = (cookies) => {
    for (const c of cookies || []) {
      if (!c || !c.name) continue;
      if (c.expirationDate && c.expirationDate * 1000 <= Date.now()) continue;
      const old = byName.get(c.name);
      const oldExp = old && old.expirationDate ? old.expirationDate : 0;
      const newExp = c.expirationDate || 0;
      if (!old || newExp >= oldExp) byName.set(c.name, c);
    }
  };

  const query = async (details) => {
    try {
      add(await chrome.cookies.getAll(details));
    } catch (_) {
      // 某些 Chrome 版本不支持某个过滤条件，忽略后继续其它查询
    }
  };

  await query({ domain: 'javlibrary.com' });
  for (const url of JAVLIB_COOKIE_URLS) {
    await query({ url });
    for (const partitionKey of JAVLIB_PARTITION_KEYS) {
      await query({ url, partitionKey });
    }
  }
  for (const partitionKey of JAVLIB_PARTITION_KEYS) {
    await query({ domain: 'javlibrary.com', partitionKey });
  }

  const cookies = Array.from(byName.values());
  const cf = cookies.find((c) => c.name === 'cf_clearance' && c.value);
  return {
    cookies,
    cf,
    header: cookies.map((c) => `${c.name}=${c.value ?? ''}`).join('; '),
    expiresAt: cf && cf.expirationDate ? new Date(cf.expirationDate * 1000).toISOString() : null,
  };
}

async function uploadSession(reason) {
  const settings = await getSettings();
  if (!settings.enabled && reason !== 'manual' && reason !== 'refresh') {
    return { ok: false, skipped: true, msg: '扩展已禁用自动同步' };
  }

  const collected = await collectCookies();
  if (!collected.cf || !collected.header) {
    const msg = '当前 Chrome 没有有效的 JavLibrary cf_clearance';
    await saveResult(false, msg);
    return { ok: false, noCookie: true, msg };
  }

  const base = serverBase(settings);
  try {
    const resp = await fetch(`${base}/api/javlibrary/session`, {
      method: 'POST',
      headers: apiHeaders(settings),
      body: JSON.stringify({
        cookie: collected.header,
        userAgent: navigator.userAgent || '',
        expiresAt: collected.expiresAt,
        source: `chrome-extension:${reason || 'sync'}`,
      }),
    });
    let data = null;
    try {
      data = await resp.json();
    } catch (_) {
      // 非 JSON 响应按 HTTP 状态处理
    }
    const ok = resp.ok && data && data.ok !== false;
    const msg = ok
      ? `已同步 JavLibrary 会话（${new Date().toLocaleTimeString()}，${collected.cookies.length} 个 Cookie）`
      : `同步失败 HTTP ${resp.status}${data && data.msg ? '：' + data.msg : ''}`;
    await saveResult(ok, msg);
    if (reason === 'manual' || reason === 'refresh') {
      notify(ok ? 'JavLibrary 会话已同步' : 'JavLibrary 会话同步失败', msg);
    }
    return { ok, msg, data };
  } catch (e) {
    const msg = `无法连接 HomeAvServer ${base}：${errorText(e)}`;
    await saveResult(false, msg);
    if (reason === 'manual' || reason === 'refresh') notify('JavLibrary 会话同步失败', msg);
    return { ok: false, networkError: true, msg };
  }
}

async function getServerStatus() {
  const settings = await getSettings();
  try {
    const resp = await fetch(`${serverBase(settings)}/api/javlibrary/session`, {
      headers: apiHeaders(settings),
      cache: 'no-store',
    });
    const data = await resp.json().catch(() => null);
    if (!resp.ok || !data || data.ok === false) {
      return { ok: false, msg: `HTTP ${resp.status}` };
    }
    return data;
  } catch (e) {
    return { ok: false, msg: errorText(e) };
  }
}

async function scheduleAlarm() {
  const settings = await getSettings();
  const minutes = Math.max(1, Number(settings.intervalMinutes) || 5);
  await chrome.alarms.clear(UPLOAD_ALARM);
  await chrome.alarms.clear(CHECK_ALARM);
  await chrome.alarms.create(UPLOAD_ALARM, { periodInMinutes: minutes, delayInMinutes: Math.min(1, minutes) });
  // Chrome 120+ 未打包扩展允许 30 秒闹钟；这里只轻量 GET 服务端状态，
  // 发现 refreshRequested 才后台刷新，不把 Cookie 每 30 秒重传一遍。
  await chrome.alarms.create(CHECK_ALARM, { periodInMinutes: 0.5, delayInMinutes: 0.5 });
  await chrome.storage.local.set({ nextAlarmMinutes: minutes, checkIntervalSeconds: 30 });
}

async function getManagedTab() {
  const stored = await chrome.storage.local.get(['managedTabId']);
  const id = stored.managedTabId;
  if (!id) return null;
  try {
    const tab = await chrome.tabs.get(id);
    if (tab && /^https:\/\/(www\.)?javlibrary\.com\//i.test(tab.url || '')) return tab;
  } catch (_) {
    // 标签已被关闭
  }
  await chrome.storage.local.remove(['managedTabId']);
  return null;
}

function cookieRemoveUrl(c) {
  const domain = (c.domain || '').replace(/^\./, '')
  const path = c.path || '/'
  return `https://${domain}${path.startsWith('/') ? path : '/' + path}`
}

/**
 * 服务端明确拒绝旧会话时，只删除 .javlibrary.com 的 cf_clearance。
 * 不删除 over18/timezone 等站点 Cookie；下一次正常导航会由 Cloudflare 重新发新 clearance。
 */
async function removeRejectedCfClearance() {
  const snapshot = await collectCookies()
  let removed = 0
  for (const c of snapshot.cookies) {
    if (c.name !== 'cf_clearance') continue
    try {
      const details = { url: cookieRemoveUrl(c), name: c.name }
      if (c.storeId) details.storeId = c.storeId
      if (c.partitionKey) details.partitionKey = c.partitionKey
      const result = await chrome.cookies.remove(details)
      if (result) removed++
    } catch (_) {
      // 旧版 Chrome 或不支持 partitionKey 的 remove 失败时继续用 cache-bust 导航尝试
    }
  }
  return removed
}

async function refreshBackground(reason) {
  if (refreshPromise) return refreshPromise;
  refreshPromise = (async () => {
    const settings = await getSettings();
    if (!settings.autoRefresh && reason !== 'manual') {
      return { ok: false, skipped: true, msg: '自动刷新已关闭' };
    }

    let tab = null;
    let created = false;
    try {
      const removed = await removeRejectedCfClearance()
      if (removed > 0) {
        await chrome.storage.local.set({ lastRefreshRemovedCookies: removed })
      }
      tab = await getManagedTab();
      const freshUrl = `${JAVLIB_URL}?_jlv=${Date.now()}`
      if (tab) {
        await chrome.tabs.update(tab.id, { url: freshUrl, active: false })
      } else {
        tab = await chrome.tabs.create({ url: freshUrl, active: false });
        created = true;
        await chrome.storage.local.set({ managedTabId: tab.id });
      }

      let accessDenied = false;
      for (let i = 0; i < 80; i++) {
        await sleep(750);
        let current = null;
        try {
          current = await chrome.tabs.get(tab.id);
          const title = `${current.title || ''} ${current.url || ''}`;
          if (/Access denied|Attention Required|Cloudflare.*restrict/i.test(title)) {
            accessDenied = true;
            break;
          }
        } catch (_) {
          break;
        }

        // 必须等 Cloudflare 挑战页真正离开，再上传 Cookie；否则可能把刚被服务端判定失效、
        // 但浏览器尚未覆盖的旧 cf_clearance 原样传回去。
        const titleText = current.title || '';
        const challengeTitle = /Just a moment|Checking your browser|请稍候|正在验证|Verifying you are human|Attention Required/i.test(titleText);
        if (current.status === 'complete' && !challengeTitle) {
          const refreshedCookies = await collectCookies();
          if (refreshedCookies.cf) {
            const result = await uploadSession('refresh');
            if (result.ok) {
              await chrome.storage.local.remove(['managedTabId']);
              if (settings.closeAfterRefresh && tab && tab.id) {
                try { await chrome.tabs.remove(tab.id); } catch (_) { /* 已关闭 */ }
              }
              return { ...result, refreshed: true };
            }
            if (!result.networkError) return result;
          }
        }
      }

      const msg = accessDenied
        ? '后台刷新被 Cloudflare Access denied，需要人工打开 JavLibrary 或更换出口'
        : '后台刷新 60 秒内没有取得新的 cf_clearance';
      await saveResult(false, msg);
      if (created && tab && tab.id) {
        try { await chrome.tabs.remove(tab.id); } catch (_) { /* ignore */ }
        await chrome.storage.local.remove(['managedTabId']);
      }
      notify('JavLibrary 会话刷新失败', msg);
      return { ok: false, msg, accessDenied };
    } catch (e) {
      const msg = `后台刷新失败：${errorText(e)}`;
      await saveResult(false, msg);
      if (created && tab && tab.id) {
        try { await chrome.tabs.remove(tab.id); } catch (_) { /* ignore */ }
        await chrome.storage.local.remove(['managedTabId']);
      }
      if (reason === 'manual') notify('JavLibrary 会话刷新失败', msg);
      return { ok: false, msg };
    }
  })();
  try {
    return await refreshPromise;
  } finally {
    refreshPromise = null;
  }
}

async function syncCycle(reason) {
  const settings = await getSettings();
  const server = await getServerStatus();
  if (server && server.ok && server.refreshRequested) {
    if (settings.autoRefresh) return refreshBackground('server-request');
    return { ok: false, msg: '服务端要求刷新会话，但扩展已关闭自动刷新' };
  }
  const upload = await uploadSession(reason);
  if (upload.ok) return upload;
  if (!upload.noCookie) return upload;
  if (settings.autoRefresh) return refreshBackground('alarm');
  return upload;
}

async function checkServerRefreshRequest() {
  const settings = await getSettings();
  if (!settings.enabled || !settings.autoRefresh) {
    return { ok: false, skipped: true, msg: '自动检查/刷新已关闭' };
  }
  const server = await getServerStatus();
  if (!server || !server.ok) return { ok: false, msg: server?.msg || '服务端不可达' };
  if (server.refreshRequested) return refreshBackground('server-request');
  if (server.needsRefresh) {
    const local = await collectCookies();
    if (local.cf) return uploadSession('server-empty');
    return refreshBackground('missing-cookie');
  }
  return { ok: true, skipped: true };
}

chrome.runtime.onInstalled.addListener(() => {
  scheduleAlarm();
  uploadSession('installed');
});

chrome.runtime.onStartup.addListener(() => {
  scheduleAlarm();
  setTimeout(() => uploadSession('startup'), 1500);
});

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === UPLOAD_ALARM) syncCycle('alarm');
  if (alarm.name === CHECK_ALARM) checkServerRefreshRequest();
});

chrome.cookies.onChanged.addListener((changeInfo) => {
  const c = changeInfo && changeInfo.cookie;
  if (!c || !/(^|\.)javlibrary\.com$/i.test(c.domain || '')) return;
  clearTimeout(cookieUploadTimer);
  cookieUploadTimer = setTimeout(() => uploadSession('cookie-change'), 1800);
});

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  (async () => {
    switch (message && message.type) {
      case 'uploadNow':
        return uploadSession('manual');
      case 'refreshNow':
        return refreshBackground('manual');
      case 'reschedule':
        await scheduleAlarm();
        return { ok: true, msg: '定时设置已更新' };
      case 'getStatus': {
        const settings = await getSettings();
        const local = await chrome.storage.local.get(['lastResult', 'lastOk', 'lastAt', 'nextAlarmMinutes']);
        const server = await getServerStatus();
        return { ok: true, settings, local, server };
      }
      default:
        return { ok: false, msg: '未知消息类型' };
    }
  })().then(sendResponse).catch((e) => sendResponse({ ok: false, msg: errorText(e) }));
  return true;
});

scheduleAlarm();
