const DEFAULTS = {
  serverUrl: 'http://127.0.0.1:3000',
  token: '',
  intervalMinutes: 5,
  enabled: true,
  autoRefresh: true,
  closeAfterRefresh: true,
};
const $ = (id) => document.getElementById(id);

function fmtTime(value) {
  if (!value) return '';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? value : d.toLocaleString();
}

async function load() {
  const s = await chrome.storage.sync.get(DEFAULTS);
  $('serverUrl').value = s.serverUrl || DEFAULTS.serverUrl;
  $('token').value = s.token || '';
  $('intervalMinutes').value = s.intervalMinutes || DEFAULTS.intervalMinutes;
  $('enabled').checked = s.enabled !== false;
  $('autoRefresh').checked = s.autoRefresh !== false;
  $('closeAfterRefresh').checked = s.closeAfterRefresh !== false;
  const st = await chrome.storage.local.get(['lastResult', 'lastOk', 'lastAt']);
  $('status').textContent = st.lastResult
    ? `${st.lastOk ? '最近结果：成功' : '最近结果：失败'} · ${fmtTime(st.lastAt)}\n${st.lastResult}`
    : '尚未同步。打开过 JavLibrary 后点击「立即同步当前 Cookie」。';
}

$('save').onclick = async () => {
  const settings = {
    serverUrl: $('serverUrl').value.trim() || DEFAULTS.serverUrl,
    token: $('token').value.trim(),
    intervalMinutes: Math.max(1, Number($('intervalMinutes').value) || 5),
    enabled: $('enabled').checked,
    autoRefresh: $('autoRefresh').checked,
    closeAfterRefresh: $('closeAfterRefresh').checked,
  };
  await chrome.storage.sync.set(settings);
  await chrome.runtime.sendMessage({ type: 'reschedule' });
  $('status').textContent = '设置已保存，后台定时任务已更新。';
};

$('upload').onclick = () => {
  $('status').textContent = '正在同步当前 Cookie…';
  chrome.runtime.sendMessage({ type: 'uploadNow' }, (res) => {
    $('status').textContent = res && res.msg ? res.msg : '已完成';
  });
};

$('refresh').onclick = () => {
  $('status').textContent = '正在后台打开 JavLibrary 并等待 Cloudflare 完成，不会切换当前标签页…';
  chrome.runtime.sendMessage({ type: 'refreshNow' }, (res) => {
    $('status').textContent = res && res.msg ? res.msg : '已完成';
  });
};

load();
