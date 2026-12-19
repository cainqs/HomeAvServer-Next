import { useEffect, useState } from 'react'
import { X } from 'lucide-react'
import { get } from '../../api/client'
import { TaskDetailsPage } from './TaskDetailsPage'
import { cn } from '../../lib/utils'

interface TaskTab {
  id: number
  name?: string
  source?: string
}

const STORAGE_KEY = 'homeav_task_detail_tabs_v1'

function loadTabs(): TaskTab[] {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    if (!raw) return []
    const arr = JSON.parse(raw)
    if (!Array.isArray(arr)) return []
    return arr
      .map((x) => ({ id: Number(x?.id), name: x?.name ? String(x.name) : undefined, source: x?.source ? String(x.source) : undefined }))
      .filter((x) => Number.isInteger(x.id) && x.id > 0)
  } catch { return [] }
}

function saveTabs(tabs: TaskTab[]) {
  try { localStorage.setItem(STORAGE_KEY, JSON.stringify(tabs)) } catch { /* ignore */ }
}

function sourceLabel(tab: TaskTab): string {
  const raw = `${tab.source ?? ''} ${tab.name ?? ''}`.toLowerCase()
  if (raw.includes('javbus')) return 'JavBus'
  if (raw.includes('javlibrary')) return 'JavLibrary'
  if (raw.includes('tabs')) return '多源'
  return tab.source ? tab.source : '任务'
}

function sourceTone(label: string): string {
  if (label === 'JavBus') return 'bg-sky-500/20 text-sky-400'
  if (label === 'JavLibrary') return 'bg-emerald-500/20 text-emerald-400'
  return 'bg-[var(--bg-hover)] text-[var(--text-muted)]'
}

export function TaskDetailWindowPage() {
  const initialTabs = loadTabs()
  const addParam = (() => {
    const v = Number(new URLSearchParams(window.location.search).get('add') || 0)
    return Number.isInteger(v) && v > 0 ? v : 0
  })()
  const [tabs, setTabs] = useState<TaskTab[]>(initialTabs)
  const [activeId, setActiveId] = useState<number | null>(() => addParam || initialTabs[0]?.id || null)

  useEffect(() => {
    const qs = new URLSearchParams(window.location.search)
    const addRaw = qs.get('add')
    if (!addRaw) return
    const id = Number(addRaw)
    if (!Number.isInteger(id) || id <= 0) return
    const source = qs.get('source') || undefined
    const name = qs.get('name') || undefined
    setTabs((prev) => {
      const exists = prev.some((t) => t.id === id)
      const next = exists
        ? prev.map((t) => (t.id === id ? { ...t, source: t.source || source, name: t.name || name } : t))
        : [...prev, { id, source, name }]
      saveTabs(next)
      return next
    })
    setActiveId(id)
    window.history.replaceState(null, '', window.location.pathname)
    if (!source) {
      get<{ name?: string }>(`/api/tasks/${id}`)
        .then((task) => {
          if (!task?.name) return
          setTabs((prev) => {
            const next = prev.map((t) => (t.id === id ? { ...t, name: t.name || task.name } : t))
            saveTabs(next)
            return next
          })
        })
        .catch(() => {})
    }
  }, [])

  function closeTab(id: number) {
    setTabs((prev) => {
      const idx = prev.findIndex((t) => t.id === id)
      const next = prev.filter((t) => t.id !== id)
      saveTabs(next)
      setActiveId((cur) => {
        if (cur !== id) return cur
        return next[Math.min(Math.max(idx, 0), next.length - 1)]?.id ?? null
      })
      return next
    })
  }

  return (
    <div className="flex h-full min-h-0 flex-col">
      <div className="flex shrink-0 items-center gap-1 overflow-x-auto border-b border-[var(--border)] bg-[var(--bg-card)] px-2 py-1">
        {tabs.map((tab) => {
          const active = tab.id === activeId
          const label = sourceLabel(tab)
          return (
            <div
              key={tab.id}
              role="tab"
              aria-selected={active}
              onClick={() => setActiveId(tab.id)}
              className={cn(
                'group flex shrink-0 cursor-pointer items-center gap-1.5 rounded-t-lg border-b-2 px-2.5 py-1.5 text-xs transition-colors',
                active
                  ? 'border-[var(--accent)] bg-[var(--accent-soft)] font-medium text-[var(--text)]'
                  : 'border-transparent text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
              )}
              title={tab.name || `任务 #${tab.id}`}
            >
              <span className={cn('rounded px-1.5 py-0.5 text-[10px] font-semibold', sourceTone(label))}>{label}</span>
              <span>#{tab.id}</span>
              <button
                type="button"
                className="ml-0.5 rounded p-0.5 opacity-60 hover:bg-[var(--border)] hover:opacity-100"
                title="关闭标签页"
                onClick={(e) => { e.stopPropagation(); closeTab(tab.id) }}
              >
                <X size={11} />
              </button>
            </div>
          )
        })}
        {tabs.length === 0 && <span className="px-2 py-1 text-xs text-[var(--text-muted)]">暂无打开的任务</span>}
      </div>
      {/* 所有标签页常驻挂载、仅用 hidden 切换：切换标签不丢筛选/去VR/去115/翻页/勾选等本地状态，且各自保留滚动位置 */}
      <div className="min-h-0 flex-1 overflow-hidden">
        {tabs.length === 0 ? (
          <div className="flex h-full items-center justify-center p-8 text-sm text-[var(--text-muted)]">
            在任务列表点击任务即可在此窗口的标签页中打开详情
          </div>
        ) : (
          tabs.map((tab) => {
            const active = tab.id === activeId
            return (
              <div key={tab.id} className={cn('h-full overflow-y-auto', !active && 'hidden')}>
                <TaskDetailsPage taskId={String(tab.id)} embedded onDeleted={() => closeTab(tab.id)} />
              </div>
            )
          })
        )}
      </div>
    </div>
  )
}
