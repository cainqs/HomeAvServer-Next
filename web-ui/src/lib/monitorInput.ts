// 记录最近一次切换成功的显示器输入源（系统侧无法可靠读取当前输入源，用本地状态高亮）
const KEY = 'homeav_monitor_source_v1'
const EVENT = 'homeav:monitor-source-changed'

export function getCurrentMonitorSource(): string {
  try { return localStorage.getItem(KEY) || '' } catch { return '' }
}

export function setCurrentMonitorSource(source: string) {
  try { localStorage.setItem(KEY, source) } catch { /* ignore */ }
  try { window.dispatchEvent(new CustomEvent(EVENT, { detail: source })) } catch { /* ignore */ }
}

export function subscribeMonitorSource(cb: (source: string) => void): () => void {
  const onStorage = (e: StorageEvent) => { if (e.key === KEY) cb(getCurrentMonitorSource()) }
  const onCustom = () => cb(getCurrentMonitorSource())
  window.addEventListener('storage', onStorage)
  window.addEventListener(EVENT, onCustom)
  return () => {
    window.removeEventListener('storage', onStorage)
    window.removeEventListener(EVENT, onCustom)
  }
}
