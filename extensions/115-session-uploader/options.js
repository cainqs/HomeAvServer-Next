const DEFAULTS = { serverUrl: 'http://127.0.0.1:3000', token: '', intervalMinutes: 30, enabled: true, offlineEnabled: true, offlineIntervalMinutes: 1, showLocalBadges: true };
const $ = (id) => document.getElementById(id);

async function load() {
  const s = await chrome.storage.sync.get(DEFAULTS);
  $('serverUrl').value = s.serverUrl || DEFAULTS.serverUrl;
  $('token').value = s.token || '';
  $('intervalMinutes').value = s.intervalMinutes || 30;
  $('enabled').checked = s.enabled !== false;
  $('offlineEnabled').checked = s.offlineEnabled !== false;
  $('offlineIntervalMinutes').value = s.offlineIntervalMinutes || 1;
  $('showLocalBadges').checked = s.showLocalBadges !== false;
  const st = await chrome.storage.local.get(['lastResult', 'offlineLast']);
  $('status').textContent = st.lastResult ? `最近结果：${st.lastResult}` : '尚未上传过。';
  $('offlineStatus').textContent = st.offlineLast ? `最近离线队列结果：${st.offlineLast}` : '尚无记录';
  const bd = await chrome.storage.local.get(['badgeDiag']);
  if (bd.badgeDiag) {
    try {
      const d = JSON.parse(bd.badgeDiag);
      const el = document.getElementById('badgeStatus');
      if (el) {
        let txt = `最近角标扫描：${d.at || ''} · 文件 ${d.fileTargets ?? 0} / 文件夹 ${d.folderTargets ?? 0} · 插入 ${d.addedCount ?? 0} · DOM内角标 ${d.badgeInDom ?? 0} · 番号 ${(d.codes || []).join(',') || '无'} · 本地已有 ${(d.existing || []).join(',') || '无'}`;
        if (d.sample) txt += `\n样例 target: ${d.sample.target}\n样例 host: ${d.sample.host}\nhostText: ${d.sample.hostText || ''}`;
        el.textContent = txt;
      }
    } catch (e) { /* ignore */ }
  }
}

$('save').onclick = async () => {
  const settings = {
    serverUrl: $('serverUrl').value.trim() || DEFAULTS.serverUrl,
    token: $('token').value.trim(),
    intervalMinutes: Math.max(5, Number($('intervalMinutes').value) || 30),
    enabled: $('enabled').checked,
    offlineEnabled: $('offlineEnabled').checked,
    offlineIntervalMinutes: Math.max(0.5, Number($('offlineIntervalMinutes').value) || 1),
    showLocalBadges: $('showLocalBadges').checked,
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

$('pollOffline').onclick = () => {
  $('offlineStatus').textContent = '正在检查队列…';
  chrome.runtime.sendMessage({ type: 'pollOffline' }, (res) => {
    if (res && res.busy) $('offlineStatus').textContent = '当前正在处理上一批任务，请稍后。';
    else if (res && res.empty) $('offlineStatus').textContent = '队列为空。';
    else if (res && res.msg) $('offlineStatus').textContent = `${res.ok ? '完成' : '失败'}：${res.msg}`;
    else $('offlineStatus').textContent = '已检查。';
  });
};

load();
