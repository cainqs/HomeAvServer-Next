import { useEffect, useState } from 'react'
import { Link, useLocation, useNavigate } from 'react-router-dom'
import { Bug, Clapperboard, LayoutGrid, EyeOff, Monitor, X } from 'lucide-react'
import { cn } from '../lib/utils'
import { useCoverMosaic } from '../lib/mosaic'
import { activateTaskTab, closeTaskTab, taskTabLabel, taskTabTaskIds, taskTabTone, useTaskTabs } from '../lib/taskTabs'
import { get } from '../api/client'
import { switchMonitorInput } from '../lib/monitorSwitch'
import { useHotkeys } from '../lib/useHotkeys'
import { getCurrentMonitorSource, setCurrentMonitorSource, subscribeMonitorSource } from '../lib/monitorInput'
import { getDesktopNative } from '../lib/desktop'

const links = [
  { to: '/config', label: '管理', icon: <LayoutGrid size={16} />, section: 'manage' },
  { to: '/avplayer', label: 'AvPlayer', icon: <Clapperboard size={16} />, section: 'avplayer' },
  { to: '/crawler', label: '爬虫', icon: <Bug size={16} />, section: 'crawler' },
] as const

interface MonitorSource { key: string; label: string; desc?: string; enabled: boolean }
const FALLBACK_MONITOR_SOURCES: MonitorSource[] = [
  { key: 'hdmi1', label: 'HDMI1', enabled: true },
  { key: 'hdmi2', label: 'HDMI2', enabled: true },
  { key: 'dp', label: 'DP', enabled: true },
  { key: 'typec', label: 'Type-C', enabled: true },
]

/** 全局顶部导航：管理 / AvPlayer / 爬虫 三系统入口。 */
export function TopNav() {
  const { pathname } = useLocation()
  const navigate = useNavigate()
  const { tabs: taskTabs, activeId: activeTaskTabId } = useTaskTabs()
  const onTaskWindow = pathname === '/crawler/tasks-window' || pathname.startsWith('/crawler/tasks-window/')
  const [mosaic, setMosaic] = useCoverMosaic()
  const [switching, setSwitching] = useState<string | null>(null)
  const [monitorTip, setMonitorTip] = useState('')
  const [activeSource, setActiveSource] = useState<string>(() => getCurrentMonitorSource())
  const [monitorSources, setMonitorSources] = useState<MonitorSource[]>(FALLBACK_MONITOR_SOURCES)

  useEffect(() => subscribeMonitorSource(setActiveSource), [])

  // 输入源列表从 server 端显示器配置文件读取；配置中心保存后通过自定义事件刷新
  useEffect(() => {
    let cancelled = false
    async function loadSources() {
      try {
        const res = await get<{ sources?: MonitorSource[] }>('/api/monitor/input')
        if (!cancelled && Array.isArray(res.sources) && res.sources.length > 0) setMonitorSources(res.sources)
      } catch { /* 使用默认输入源 */ }
    }
    void loadSources()
    const onChanged = () => { void loadSources() }
    window.addEventListener('homeav:monitor-config-changed', onChanged)
    return () => {
      cancelled = true
      window.removeEventListener('homeav:monitor-config-changed', onChanged)
    }
  }, [])

  // M：切换脱敏模式（全局快捷键）
  useHotkeys({ m: () => setMosaic(!mosaic) })

  // Ctrl/Cmd+M：最小化当前窗口（桌面壳内生效）
  useEffect(() => {
    function onKeyDown(e: KeyboardEvent) {
      if (!(e.ctrlKey || e.metaKey) || e.shiftKey || e.altKey) return
      if (e.key.toLowerCase() !== 'm') return
      const native = getDesktopNative() as { minimizeWindow?: () => Promise<unknown> } | null
      if (!native?.minimizeWindow) return
      e.preventDefault()
      void native.minimizeWindow()
    }
    window.addEventListener('keydown', onKeyDown, true)
    return () => window.removeEventListener('keydown', onKeyDown, true)
  }, [])

  async function quickSwitchMonitor(key: string, label: string) {
    if (switching) return
    setSwitching(key)
    setMonitorTip('')
    try {
      const res = await switchMonitorInput(key)
      if (!res.ok) throw new Error(res.error || '切换失败')
      let tip = `已切换到 ${label}${res.simulated ? '（模拟）' : ''}`
      if (res.sync && res.sync.ok === false) {
        const errs = [res.sync.mouse && res.sync.mouse.ok === false ? `鼠标：${res.sync.mouse.error || '失败'}` : '', res.sync.keyboard && res.sync.keyboard.ok === false ? `键盘：${res.sync.keyboard.error || '失败'}` : ''].filter(Boolean)
        if (errs.length) tip += `（同步失败 ${errs.join('，')}）`
      }
      setMonitorTip(tip)
      setCurrentMonitorSource(key)
    } catch (e) {
      setMonitorTip(`切换失败：${(e as Error).message}`)
    } finally {
      setSwitching(null)
    }
  }

  function openTaskTab(id: number) {
    activateTaskTab(id)
    if (!onTaskWindow) navigate('/crawler/tasks-window')
  }

  function closeTaskTabAndMaybeLeave(id: number) {
    const next = closeTaskTab(id)
    if (onTaskWindow && next == null) navigate('/crawler/tasks')
  }

  function isActive(section: string): boolean {
    if (section === 'avplayer') return pathname.startsWith('/avplayer')
    if (section === 'crawler') return pathname.startsWith('/crawler')
    return !pathname.startsWith('/avplayer') && !pathname.startsWith('/crawler')
  }

  return (
    <header
      className="relative z-20 flex shrink-0 flex-wrap items-center gap-x-2 gap-y-1.5 border-b border-[var(--border)] bg-[color-mix(in_srgb,var(--bg-card)_72%,transparent)] pb-2 pl-[calc(env(safe-area-inset-left)+0.75rem)] pr-[calc(env(safe-area-inset-right)+0.75rem)] pt-[calc(env(safe-area-inset-top)+0.5rem)] backdrop-blur-2xl md:h-12 md:flex-nowrap md:items-center md:gap-3 md:px-4 md:py-0"
    >
      <div className="order-1 mr-0 flex shrink-0 items-center gap-2 text-[14px] font-semibold tracking-[-0.015em] sm:text-[15px] md:order-none md:mr-2">
        <span className="inline-block h-2.5 w-2.5 rounded-full bg-[var(--accent)] shadow-[0_0_10px_color-mix(in_srgb,var(--accent)_55%,transparent)]" />
        <span>
          <span className="text-[var(--accent)]">Home</span><span className="text-[var(--text)]">Server</span>
        </span>
      </div>
      <nav
        className="order-3 flex w-full items-center gap-0.5 rounded-[10px] border border-[var(--border)] bg-[color-mix(in_srgb,var(--bg)_55%,transparent)] p-1 scroll-x md:order-none md:w-auto"
        aria-label="主功能切换"
      >
        {links.map((l) => {
          const active = isActive(l.section)
          return (
            <Link
              key={l.to}
              to={l.to}
              aria-current={active ? 'page' : undefined}
              className={cn(
                'flex h-10 flex-1 items-center justify-center gap-1.5 rounded-[7px] px-2 text-[13px] transition-colors duration-150 md:h-7 md:flex-none md:justify-start md:px-3',
                'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[var(--ring)]',
                active
                  ? 'bg-[var(--bg-elevated)] font-medium text-[var(--text)] shadow-[0_1px_2px_rgb(0_0_0/0.35)]'
                  : 'text-[var(--text-muted)] hover:text-[var(--text)]',
              )}
            >
              {l.icon}
              <span>{l.label}</span>
            </Link>
          )
        })}
        <button
          type="button"
          role="switch"
          aria-checked={mosaic}
          onClick={() => setMosaic(!mosaic)}
          title={mosaic ? '脱敏模式已开启（快捷键 M）：所有 AV 封面以大面积马赛克显示，点击关闭' : '开启脱敏模式（快捷键 M）：所有 AV 封面以大面积马赛克显示'}
          className={cn(
            'ml-1 flex h-10 shrink-0 items-center gap-1.5 rounded-full border px-2.5 text-[12px] transition-colors md:ml-1.5 md:h-7',
            'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[var(--ring)]',
            mosaic
              ? 'border-[var(--warn)]/50 bg-[color-mix(in_srgb,var(--warn)_14%,transparent)] text-[var(--warn)]'
              : 'border-[var(--border)] text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
          )}
        >
          <EyeOff size={13} />
          <span>脱敏</span>
          <span className={cn('relative ml-0.5 h-[18px] w-7 rounded-full transition-colors', mosaic ? 'bg-[var(--warn)]' : 'bg-[var(--border-strong)]')}>
            <span className={cn('absolute top-[3px] h-3 w-3 rounded-full bg-white shadow transition-all', mosaic ? 'left-[15px]' : 'left-[3px]')} />
          </span>
        </button>
      </nav>
      {/* 爬虫任务详情标签页：位于「脱敏」之后；点击在主界面切换任务详情，切换标签/页面不丢筛选状态 */}
      {taskTabs.length > 0 && (
        <div
          className="order-4 flex w-full min-w-0 flex-1 items-center gap-1 overflow-x-auto scroll-x md:order-none md:w-auto"
          role="tablist"
          aria-label="爬虫任务详情标签页"
        >
          {taskTabs.map((tab) => {
            const active = onTaskWindow && tab.id === activeTaskTabId
            const label = taskTabLabel(tab)
            const taskIds = taskTabTaskIds(tab)
            return (
              <div
                key={tab.id}
                role="tab"
                aria-selected={active}
                onClick={() => openTaskTab(tab.id)}
                title={taskIds.length > 1 ? `合并任务：${taskIds.map((id) => `#${id}`).join('、')}` : (tab.name || `任务 #${tab.id}`)}
                className={cn(
                  'group flex h-9 shrink-0 cursor-pointer items-center gap-1 rounded-[7px] border px-2 text-[11px] transition-colors md:h-7',
                  active
                    ? 'border-[var(--accent)]/60 bg-[var(--accent-soft)] font-medium text-[var(--text)]'
                    : 'border-[var(--border)] text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
                )}
              >
                <span className={cn('rounded px-1 py-0.5 text-[10px] font-semibold', taskTabTone(label))}>{label}</span>
                <span>#{tab.id}</span>
                {taskIds.length > 1 && (
                  <span className="rounded bg-[var(--bg-hover)] px-1 text-[10px] text-[var(--text-muted)]">+{taskIds.length - 1}</span>
                )}
                <button
                  type="button"
                  className="ml-0.5 rounded p-1 opacity-60 hover:bg-[var(--border)] hover:opacity-100 md:p-0.5"
                  title="关闭标签页"
                  onClick={(e) => { e.stopPropagation(); closeTaskTabAndMaybeLeave(tab.id) }}
                >
                  <X size={11} />
                </button>
              </div>
            )
          })}
        </div>
      )}
      <div className="order-2 ml-auto flex shrink-0 items-center gap-1 md:order-none md:ml-auto">
        {monitorTip && (
          <span className="mr-1 hidden max-w-[220px] truncate text-[11px] text-[var(--text-muted)] lg:inline" title={monitorTip}>
            {monitorTip}
          </span>
        )}
        <span className="mr-0.5 hidden items-center gap-1 text-[11px] text-[var(--text-muted)] xl:flex">
          <Monitor size={12} /> 显示器
        </span>
        {monitorSources.map((s) => (
          <button
            key={s.key}
            type="button"
            disabled={switching != null || s.enabled === false}
            onClick={() => void quickSwitchMonitor(s.key, s.label)}
            title={`切换显示器输入源：${s.label}${s.desc ? `（${s.desc}）` : ''}`}
            aria-pressed={activeSource === s.key}
            className={cn(
              'h-9 min-w-[40px] rounded-[7px] border px-2.5 text-[11px] font-medium transition-colors md:h-7 md:min-w-0 md:px-2',
              'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[var(--ring)]',
              activeSource === s.key
                ? 'border-[var(--accent)]/60 bg-[var(--accent-soft)] text-[var(--accent)]'
                : 'border-[var(--border)] text-[var(--text-muted)] hover:border-[var(--border-strong)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
              switching === s.key && 'border-[var(--accent)] text-[var(--accent)]',
              switching != null && switching !== s.key && 'opacity-50',
            )}
          >
            {switching === s.key ? '…' : s.label}
          </button>
        ))}
      </div>
    </header>
  )
}
