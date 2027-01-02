const $ = (id) => document.getElementById(id);

function text(value) {
  return String(value ?? '').replace(/[&<>]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' }[c]));
}

function fmt(value) {
  if (!value) return '未知';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? value : d.toLocaleString();
}

async function refresh() {
  const res = await chrome.runtime.sendMessage({ type: 'getStatus' });
  const settings = res && res.settings ? res.settings : {};
  const server = res && res.server ? res.server : { ok: false, msg: '无返回' };
  const local = res && res.local ? res.local : {};

  if (server.ok) {
    const good = server.hasCookie && !server.needsRefresh;
    $('server').innerHTML =
      `<div class="${good ? 'ok' : 'bad'}">Server：${good ? '会话可用' : '需要刷新'}</div>` +
      `<div>地址：<code>${text(settings.serverUrl)}</code></div>` +
      `<div class="muted">同步时间：${text(fmt(server.updatedAt))}<br>到期：${text(fmt(server.expiresAt))}<br>` +
      `Cookie ${Number(server.cookieLength || 0)} 字符 · UA ${Number(server.userAgentLength || 0)} 字符</div>`;
  } else {
    $('server').innerHTML =
      `<div class="bad">Server：连接失败</div><div>${text(server.msg || '')}</div>` +
      `<div class="muted"><code>${text(settings.serverUrl)}</code></div>`;
  }

  const result = local.lastResult || '尚未同步';
  $('local').innerHTML =
    `<div class="${local.lastOk ? 'ok' : 'bad'}">扩展：${local.lastOk ? '最近一次成功' : '尚无成功记录'}</div>` +
    `<div>${text(result)}</div>` +
    `<div class="muted">每 ${text(local.nextAlarmMinutes || settings.intervalMinutes || 5)} 分钟检查；自动刷新：${settings.autoRefresh === false ? '关' : '开'}</div>`;
}

async function call(type, button) {
  button.disabled = true;
  const old = button.textContent;
  button.textContent = type === 'refreshNow' ? '后台刷新中…' : '同步中…';
  const res = await chrome.runtime.sendMessage({ type });
  button.disabled = false;
  button.textContent = old;
  $('local').textContent = res && res.msg ? res.msg : '已完成';
  setTimeout(refresh, 400);
}

$('upload').onclick = (e) => call('uploadNow', e.currentTarget);
$('refresh').onclick = (e) => call('refreshNow', e.currentTarget);
$('options').onclick = () => chrome.runtime.openOptionsPage();
refresh();
