import { useEffect, useState } from 'react'

/** 爬虫任务详情标签页（显示在主界面顶部标题栏「脱敏」之后）。 */
export interface TaskTab {
  id: number
  name?: string
  source?: string
}

const STORAGE_KEY = 'homeav_task_detail_tabs_v1'
const EVENT_NAME = 'homeav:task-tabs-changed'

function sanitize(arr: unknown): TaskTab[] {
  if (!Array.isArray(arr)) return []
  return arr
    .map((x: any) => ({
      id: Number(x?.id),
      name: x?.name ? String(x.name) : undefined,
      source: x?.source ? String(x.source) : undefined,
    }))
    .filter((x) => Number.isInteger(x.id) && x.id > 0)
}

function readTabs(): TaskTab[] {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    return raw ? sanitize(JSON.parse(raw)) : []
  } catch { return [] }
}

let tabs: TaskTab[] = typeof window !== 'undefined' ? readTabs() : []
let activeId: number | null = tabs[0]?.id ?? null

function persist() {
  try { localStorage.setItem(STORAGE_KEY, JSON.stringify(tabs)) } catch { /* ignore */ }
}

function notify() {
  try { window.dispatchEvent(new Event(EVENT_NAME)) } catch { /* ignore */ }
}

function syncFromStorage() {
  const fresh = readTabs()
  const same = fresh.length === tabs.length && fresh.every((t, i) => t.id === tabs[i].id && t.name === tabs[i].name && t.source === tabs[i].source)
  if (!same) {
    tabs = fresh
    if (activeId != null && !tabs.some((t) => t.id === activeId)) activeId = tabs[0]?.id ?? null
  }
  if (activeId == null && tabs.length > 0) activeId = tabs[0].id
}

export function getTaskTabs(): TaskTab[] { return tabs }
export function getActiveTaskTabId(): number | null { return activeId }

export function addTaskTab(tab: TaskTab): void {
  const id = Number(tab.id)
  if (!Number.isInteger(id) || id <= 0) return
  syncFromStorage()
  const exists = tabs.some((t) => t.id === id)
  tabs = exists
    ? tabs.map((t) => (t.id === id ? { ...t, name: t.name || tab.name, source: t.source || tab.source } : t))
    : [...tabs, { id, name: tab.name, source: tab.source }]
  activeId = id
  persist()
  notify()
}

export function setTaskTabMeta(id: number, patch: { name?: string; source?: string }): void {
  let changed = false
  tabs = tabs.map((t) => {
    if (t.id !== id) return t
    const next = { ...t, name: t.name || patch.name, source: t.source || patch.source }
    if (next.name !== t.name || next.source !== t.source) changed = true
    return next
  })
  if (changed) { persist(); notify() }
}

export function activateTaskTab(id: number): void {
  syncFromStorage()
  if (!tabs.some((t) => t.id === id)) return
  if (activeId === id) return
  activeId = id
  notify()
}

/** 关闭标签页并返回新的激活 id（没有标签时返回 null）。 */
export function closeTaskTab(id: number): number | null {
  syncFromStorage()
  const idx = tabs.findIndex((t) => t.id === id)
  if (idx < 0) return activeId
  tabs = tabs.filter((t) => t.id !== id)
  if (activeId === id) activeId = tabs[Math.min(Math.max(idx, 0), tabs.length - 1)]?.id ?? null
  persist()
  notify()
  return activeId
}

export function taskTabLabel(tab: TaskTab): string {
  const raw = `${tab.source ?? ''} ${tab.name ?? ''}`.toLowerCase()
  if (raw.includes('javbus')) return 'JavBus'
  if (raw.includes('javlibrary')) return 'JavLibrary'
  if (raw.includes('tabs')) return '多源'
  return tab.source ? tab.source : '任务'
}

export function taskTabTone(label: string): string {
  if (label === 'JavBus') return 'bg-sky-500/20 text-sky-400'
  if (label === 'JavLibrary') return 'bg-emerald-500/20 text-emerald-400'
  return 'bg-[var(--bg-hover)] text-[var(--text-muted)]'
}

export function useTaskTabs(): { tabs: TaskTab[]; activeId: number | null } {
  const [state, setState] = useState(() => {
    syncFromStorage()
    return { tabs: [...tabs], activeId }
  })
  useEffect(() => {
    const sync = () => {
      syncFromStorage()
      setState({ tabs: [...tabs], activeId })
    }
    const onStorage = (e: StorageEvent) => { if (e.key === STORAGE_KEY) sync() }
    window.addEventListener(EVENT_NAME, sync)
    window.addEventListener('storage', onStorage)
    sync()
    return () => {
      window.removeEventListener(EVENT_NAME, sync)
      window.removeEventListener('storage', onStorage)
    }
  }, [])
  return state
}
