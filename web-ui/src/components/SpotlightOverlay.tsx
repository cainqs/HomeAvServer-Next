import { useEffect, useRef, useState } from 'react'
import { Play, Search, X } from 'lucide-react'
import { post } from '../api/client'
import { Cover } from './Cover'
import { Spinner } from './ui/spinner'
import { getMountPrefix, setMountPrefix, setMountRoot } from './player/playLocal'
import { playSingleLocal } from './player/playPlaylist'

interface SpotlightMatch {
  code: string
  file: string
}

interface SpotlightFindResponse {
  matches?: SpotlightMatch[]
  notFound?: string[]
  mountPrefix?: string | null
}

function fileName(path: string): string {
  return path.split(/[\\/]/).filter(Boolean).pop() ?? path
}

export function SpotlightOverlay() {
  const [open, setOpen] = useState(false)
  const [query, setQuery] = useState('')
  const [match, setMatch] = useState<SpotlightMatch | null>(null)
  const [status, setStatus] = useState<'idle' | 'searching' | 'found' | 'not-found' | 'error'>('idle')
  const [error, setError] = useState('')
  const [playing, setPlaying] = useState(false)
  const inputRef = useRef<HTMLInputElement>(null)
  const sequenceRef = useRef(0)

  function close() {
    sequenceRef.current++
    setOpen(false)
    setQuery('')
    setMatch(null)
    setStatus('idle')
    setError('')
    setPlaying(false)
  }

  function show() {
    setError('')
    setMatch(null)
    setStatus('idle')
    setQuery('')
    setOpen(true)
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
    const code = query.trim().toUpperCase()
    const seq = ++sequenceRef.current
    setError('')
    setMatch(null)
    if (!code) {
      setStatus('idle')
      return
    }
    setStatus('searching')
    const timer = window.setTimeout(async () => {
      try {
        const res = await post<SpotlightFindResponse>('/api/codeplay/find', { codes: [code] })
        if (seq !== sequenceRef.current) return
        if (res.mountPrefix) {
          setMountRoot(res.mountPrefix)
          if (!getMountPrefix()) setMountPrefix(res.mountPrefix)
        }
        const first = res.matches?.[0] ?? null
        setMatch(first)
        setStatus(first ? 'found' : 'not-found')
      } catch (e) {
        if (seq !== sequenceRef.current) return
        setMatch(null)
        setStatus('error')
        setError((e as Error).message)
      }
    }, 180)
    return () => window.clearTimeout(timer)
  }, [open, query])

  async function playMatch() {
    if (!match || playing) return
    setPlaying(true)
    setError('')
    try {
      const ok = await playSingleLocal(match.file)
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

  useEffect(() => {
    if (!open) return
    function onKeyDown(e: KeyboardEvent) {
      if (e.isComposing) return
      if (e.key === 'Escape') {
        e.preventDefault()
        e.stopPropagation()
        close()
        return
      }
      if (e.code === 'Space' && match) {
        e.preventDefault()
        e.stopPropagation()
        void playMatch()
      }
    }
    window.addEventListener('keydown', onKeyDown, true)
    return () => window.removeEventListener('keydown', onKeyDown, true)
  }, [open, match, playing])

  if (!open) return null

  return (
    <div
      className="fixed inset-0 z-[100] flex items-start justify-center bg-black/35 px-4 pt-[16vh] backdrop-blur-[2px]"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) close()
      }}
    >
      <div
        role="dialog"
        aria-modal="true"
        aria-label="番号快速查找"
        className="w-full max-w-2xl overflow-hidden rounded-2xl border border-white/15 bg-[var(--bg-card)] shadow-2xl shadow-black/40"
      >
        <div className="flex items-center gap-3 border-b border-[var(--border)] px-4">
          <Search size={21} className="shrink-0 text-[var(--text-muted)]" />
          <input
            ref={inputRef}
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="输入番号，例如 VDD-100"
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

        {status === 'idle' && (
          <div className="px-5 py-4 text-sm text-[var(--text-muted)]">
            输入番号即自动查找所有本地文件；<kbd className="rounded border border-[var(--border)] px-1.5 py-0.5 text-xs">Esc</kbd> 关闭。
          </div>
        )}

        {status === 'searching' && !match && (
          <div className="flex items-center gap-2 px-5 py-4 text-sm text-[var(--text-muted)]">
            <Spinner className="h-4 w-4" /> 正在查找本地文件…
          </div>
        )}

        {status === 'not-found' && (
          <div className="px-5 py-4 text-sm text-[var(--text-muted)]">没有找到本地文件：{query.trim().toUpperCase()}</div>
        )}

        {error && <div className="px-5 py-4 text-sm text-[var(--danger)]">{error}</div>}

        {match && (
          <div className="flex flex-col gap-4 p-5 sm:flex-row sm:items-center">
            <div className="aspect-video w-full shrink-0 overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-hover)] sm:w-56">
              <Cover localFile={match.file} className="h-full w-full object-cover" />
            </div>
            <div className="min-w-0 flex-1 space-y-2">
              <div className="text-xl font-semibold text-[var(--accent)]">{match.code}</div>
              <div className="break-all text-sm text-[var(--text-muted)]" title={match.file}>
                {fileName(match.file)}
              </div>
              <div className="flex flex-wrap items-center gap-2 pt-1 text-xs text-[var(--text-muted)]">
                <kbd className="rounded border border-[var(--border)] bg-[var(--bg-hover)] px-2 py-1 font-sans">Space</kbd>
                <button
                  type="button"
                  onClick={() => void playMatch()}
                  disabled={playing}
                  className="inline-flex items-center gap-1 text-[var(--text)] hover:text-[var(--accent)] disabled:opacity-60"
                >
                  <Play size={13} /> {playing ? '正在启动播放器…' : '播放'}
                </button>
                <span>·</span>
                <kbd className="rounded border border-[var(--border)] bg-[var(--bg-hover)] px-2 py-1 font-sans">Esc</kbd>
                <span>关闭</span>
              </div>
            </div>
          </div>
        )}
      </div>
    </div>
  )
}
