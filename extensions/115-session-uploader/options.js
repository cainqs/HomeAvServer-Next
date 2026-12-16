const DEFAULTS = { serverUrl: 'http://127.0.0.1:3000', token: '', intervalMinutes: 30, enabled: true };
const $ = (id) => document.getElementById(id);

async function load() {
  const s = await chrome.storage.sync.get(DEFAULTS);
  $('serverUrl').value = s.serverUrl || DEFAULTS.serverUrl;
  $('token').value = s.token || '';
  $('intervalMinutes').value = s.intervalMinutes || 30;
  $('enabled').checked = s.enabled !== false;
  const st = await chrome.storage.local.get(['lastResult']);
  $('status').textContent = st.lastResult ? `最近结果：${st.lastResult}` : '尚未上传过。';
}

$('save').onclick = async () => {
  const settings = {
    serverUrl: $('serverUrl').value.trim() || DEFAULTS.serverUrl,
    token: $('token').value.trim(),
    intervalMinutes: Math.max(5, Number($('intervalMinutes').value) || 30),
    enabled: $('enabled').checked,
  };
  await chrome.storage.sync.set(settings);
  chrome.runtime.sendMessage({ type: 'reschedule' });
  $('status').textContent = '设置已保存。';
};

$('upload').onclick = () => {
  $('status').textContent = '上传中…';
  chrome.runtime.sendMessage({ type: 'uploadNow' }, (res) => {
    $('status').textContent = res && res.msg ? res.msg : '已完成';
  });
};

load();
