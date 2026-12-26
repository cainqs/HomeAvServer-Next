import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { Play, Search, X } from 'lucide-react'
import { post } from '../api/client'
import { Cover } from './Cover'
import { Spinner } from './ui/spinner'
import { getMountPrefix, setMountPrefix, setMountRoot } from './player/playLocal'
import { playSingleLocal } from './player/playPlaylist'
import { formatSize } from '../lib/utils'
import { getDesktopNative } from '../lib/desktop'

interface SpotlightMatch {
  code: string
  file: string
  fileName?: string
  fileSize?: number
  score?: number
  cover?: string
}

interface SpotlightSearchResponse {
  matches?: SpotlightMatch[]
}

function fileName(path: string): string {
  return path.split(/[\\/]/).filter(Boolean).pop() ?? path
}

export function SpotlightOverlay({ standalone = false }: { standalone?: boolean }) {
  const nativePanel = standalone && getDesktopNative() !== null
  const [open, setOpen] = useState(standalone)
  const [query, setQuery] = useState('')
  const [matches, setMatches] = useState<SpotlightMatch[]>([])
  const [selected, setSelected] = useState(0)
  const [status, setStatus] = useState<'idle' | 'searching' | 'found' | 'not-found' | 'error'>('idle')
  const [error, setError] = useState('')
  const [playing, setPlaying] = useState(false)
  const inputRef = useRef<HTMLInputElement>(null)
  const dialogRef = useRef<HTMLDivElement>(null)
  const sequenceRef = useRef(0)
  const selectedMatch = matches[selected] ?? null

  useLayoutEffect(() => {
    if (!nativePanel || !open || !dialogRef.current) return
    const dialog = dialogRef.current
    let frame = 0

    const reportHeight = () => {
      cancelAnimationFrame(frame)
      frame = requestAnimationFrame(() => {
        const height = Math.ceil(dialog.getBoundingClientRect().height)
        if (height > 0) {
          try { void getDesktopNative()?.resizeSpotlight?.(height) } catch { /* ignore */ }
        }
      })
    }

    reportHeight()
    const observer = new ResizeObserver(reportHeight)
    observer.observe(dialog)
    return () => {
      cancelAnimationFrame(frame)
      observer.disconnect()
    }
  }, [nativePanel, open])

  function close() {
    sequenceRef.current++
    setOpen(false)
    setQuery('')
    setMatches([])
    setSelected(0)
    setStatus('idle')
    setError('')
    setPlaying(false)
    if (standalone) {
      try { void getDesktopNative()?.hideSpotlight?.() } catch { /* ignore */ }
    }
  }

  function show() {
    setError('')
    setMatches([])
    setSelected(0)
    setStatus('idle')
    setQuery('')
    setOpen(true)
    if (nativePanel) {
      try { void getDesktopNative()?.resizeSpotlight?.(68) } catch { /* ignore */ }
    }
    requestAnimationFrame(() => {
      inputRef.current?.focus()
      inputRef.current?.select()
    })
  }

  // 原生壳全局热键 / 页面内快捷键统一走同一个入口。
  useEffect(() => {
    const openSpotlight = () => show()
    ;(window as unknown as { __homeavOpenSpotlight?: () => void }).__homeavOpenSpotlight = openSpotlight
    window.addEventListener('homeav:open-spotlight', openSpotlight)

    function onKeyDown(e: KeyboardEvent) {
      if (e.isComposing || e.repeat) return
      if ((e.metaKey || e.ctrlKey) && !e.altKey && !e.shiftKey && e.code === 'Backquote') {
        e.preventDefault()
        e.stopPropagation()
        show()
      }
    }

    window.addEventListener('keydown', onKeyDown, true)
    return () => {
      window.removeEventListener('homeav:open-spotlight', openSpotlight)
      window.removeEventListener('keydown', onKeyDown, true)
      const w = window as unknown as { __homeavOpenSpotlight?: () => void }
      if (w.__homeavOpenSpotlight === openSpotlight) delete w.__homeavOpenSpotlight
    }
  }, [])

  useEffect(() => {
    if (!open) return
    const frame = requestAnimationFrame(() => {
      inputRef.current?.focus()
      inputRef.current?.select()
    })
    return () => cancelAnimationFrame(frame)
  }, [open])

  useEffect(() => {
    if (!open) return
    function onKeyDown(e: KeyboardEvent) {
      // 独立原生面板的 Esc 必须能关闭，即使中文输入法仍处于组合状态。
      if (e.isComposing && !nativePanel) return
      if (e.key === 'Escape') {
        e.preventDefault()
        e.stopPropagation()
        close()
        return
      }
      if (e.key === 'ArrowDown' && matches.length > 0) {
        e.preventDefault()
        e.stopPropagation()
        setSelected((i) => (i + 1) % matches.length)
        return
      }
      if (e.key === 'ArrowUp' && matches.length > 0) {
        e.preventDefault()
        e.stopPropagation()
        setSelected((i) => (i - 1 + matches.length) % matches.length)
        return
      }
      if (e.code === 'Space' && selectedMatch) {
        e.preventDefault()
        e.stopPropagation()
        void playMatch(selectedMatch)
      }
    }
    window.addEventListener('keydown', onKeyDown, true)
    return () => window.removeEventListener('keydown', onKeyDown, true)
  }, [open, matches, selectedMatch, playing])

  useEffect(() => {
    if (!open || !selectedMatch) return
    document.getElementById(`spotlight-result-${selected}`)?.scrollIntoView({ block: 'nearest' })
  }, [open, selected, selectedMatch])

  useEffect(() => {
    if (!open) return
    const text = query.trim()
    const seq = ++sequenceRef.current
    setError('')
    setMatches([])
    setSelected(0)
    if (!text) {
      setStatus('idle')
      return
    }
    setStatus('searching')
    const timer = window.setTimeout(async () => {
      try {
        const res = await post<SpotlightSearchResponse>('/api/spotlight/search', { query: text, limit: 8 })
        if (seq !== sequenceRef.current) return
        const next = (res.matches ?? []).slice(0, 8)
        setMatches(next)
        setSelected(0)
        setStatus(next.length > 0 ? 'found' : 'not-found')
      } catch (e) {
        if (seq !== sequenceRef.current) return
        setMatches([])
        setStatus('error')
        setError((e as Error).message)
      }
    }, 180)
    return () => window.clearTimeout(timer)
  }, [open, query])

  async function playMatch(target: SpotlightMatch | null) {
    if (!target || playing) return
    setPlaying(true)
    setError('')
    try {
      // 兼容旧服务：没有 Spotlight 搜索接口时也沿用路径映射信息。
      if (target.file.startsWith('/') && !getMountPrefix()) {
        const prefix = target.file.match(/^(.*\/mnt)\//)?.[1]
        if (prefix) {
          setMountRoot(prefix)
          setMountPrefix(prefix)
        }
      }
      const ok = await playSingleLocal(target.file)
      if (!ok) {
        setError('无法启动本地播放器')
        return
      }
      close()
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setPlaying(false)
    }
  }

  if (!open) return null

  return (
    <div
      className={
        standalone
          ? 'fixed inset-0 z-[100] flex items-start justify-center overflow-hidden bg-[#14161a]'
          : 'fixed inset-0 z-[100] flex items-start justify-center bg-black/35 px-4 pt-[12vh] backdrop-blur-[2px]'
      }
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) close()
      }}
    >
      <div
        ref={dialogRef}
        role="dialog"
        aria-modal="true"
        aria-label="番号模糊查找"
        className={`w-full max-w-[840px] overflow-hidden rounded-2xl border border-white/15 bg-[var(--bg-card)] ${
          standalone ? '' : 'shadow-2xl shadow-black/40'
        }`}
      >
        <div className="flex items-center gap-3 border-b border-[var(--border)] px-4">
          <Search size={21} className="shrink-0 text-[var(--text-muted)]" />
          <input
            ref={inputRef}
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="输入番号或部分番号，例如 vdd 或 vdd100"
            autoComplete="off"
            autoCorrect="off"
            spellCheck={false}
            className="h-16 min-w-0 flex-1 bg-transparent text-xl font-medium text-[var(--text)] outline-none placeholder:text-[var(--text-muted)]"
          />
          {status === 'searching' && <Spinner className="h-5 w-5 shrink-0" />}
          <button
            type="button"
            onClick={close}
            className="rounded-md p-1.5 text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]"
            title="关闭（Esc）"
          >
            <X size={18} />
          </button>
        </div>

        {!nativePanel && status === 'idle' && (
          <div className="px-5 py-4 text-sm text-[var(--text-muted)]">
            输入番号或片段即自动模糊查找所有本地文件，最多显示 8 个结果。
          </div>
        )}

        {!nativePanel && status === 'searching' && matches.length === 0 && (
          <div className="flex items-center gap-2 px-5 py-4 text-sm text-[var(--text-muted)]">
            <Spinner className="h-4 w-4" /> 正在模糊搜索本地索引…
          </div>
        )}

        {!nativePanel && status === 'not-found' && (
          <div className="px-5 py-4 text-sm text-[var(--text-muted)]">没有找到匹配的本地番号：{query.trim()}</div>
        )}

        {error && <div className="px-5 py-4 text-sm text-[var(--danger)]">{error}</div>}

        {matches.length > 0 && (
          <div className="grid min-h-0 sm:grid-cols-[minmax(0,1fr)_20rem]">
            <div
              className={`space-y-1 border-b border-[var(--border)] p-2 sm:border-b-0 sm:border-r ${
                nativePanel ? '' : 'max-h-[52vh] overflow-y-auto'
              }`}
            >
              {matches.map((m, index) => {
                const active = index === selected
                return (
                  <button
                    id={`spotlight-result-${index}`}
                    key={`${m.code}-${m.file}`}
                    type="button"
                    onMouseEnter={() => setSelected(index)}
                    onClick={() => void playMatch(m)}
                    className={`flex w-full items-center gap-3 rounded-xl px-3 py-2 text-left transition ${
                      active ? 'bg-[var(--accent-soft)] text-[var(--text)]' : 'hover:bg-[var(--bg-hover)]'
                    }`}
                  >
                    <span className="w-6 shrink-0 text-right text-xs text-[var(--text-muted)]">{index + 1}</span>
                    <span className="min-w-0 flex-1">
                      <span className={`block font-semibold ${active ? 'text-[var(--accent)]' : 'text-[var(--text)]'}`}>
                        {m.code || '无番号'}
                      </span>
                      <span className="mt-0.5 block truncate text-xs text-[var(--text-muted)]" title={m.file}>
                        {m.fileName || fileName(m.file)}
                      </span>
                    </span>
                    {!!m.fileSize && <span className="shrink-0 text-xs text-[var(--text-muted)]">{formatSize(m.fileSize)}</span>}
                  </button>
                )
              })}
            </div>

            {selectedMatch && (
              <div className="flex min-w-0 flex-col p-4">
                <div className="aspect-video w-full overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-hover)]">
                  <Cover
                    key={selectedMatch.file}
                    localFile={selectedMatch.file}
                    url={selectedMatch.cover}
                    className="h-full w-full object-cover"
                  />
                </div>
                <div className="mt-3 text-lg font-semibold text-[var(--accent)]">{selectedMatch.code || '无番号'}</div>
                <div className="mt-1 break-all text-xs leading-relaxed text-[var(--text-muted)]" title={selectedMatch.file}>
                  {selectedMatch.fileName || fileName(selectedMatch.file)}
                </div>
                <button
                  type="button"
                  onClick={() => void playMatch(selectedMatch)}
                  disabled={playing}
                  className="mt-4 inline-flex items-center justify-center gap-1.5 rounded-lg bg-[var(--accent)] px-3 py-2 text-sm font-medium text-white hover:opacity-90 disabled:opacity-60"
                >
                  <Play size={15} /> {playing ? '正在启动播放器…' : '播放所选'}
                </button>
              </div>
            )}
          </div>
        )}

        {(!nativePanel || matches.length > 0) && (
          <div className="flex flex-wrap items-center gap-x-3 gap-y-1 border-t border-[var(--border)] px-4 py-2.5 text-xs text-[var(--text-muted)]">
            <span><kbd className="rounded border border-[var(--border)] px-1.5 py-0.5 font-sans">↑ ↓</kbd> 选择</span>
            <span><kbd className="rounded border border-[var(--border)] px-1.5 py-0.5 font-sans">Space</kbd> 播放</span>
            <span><kbd className="rounded border border-[var(--border)] px-1.5 py-0.5 font-sans">Esc</kbd> 关闭</span>
            <span className="ml-auto">最多 8 个结果</span>
          </div>
        )}
      </div>
    </div>
  )
}
