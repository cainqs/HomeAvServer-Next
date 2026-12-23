import { useEffect, useRef, useState } from 'react'
import { ChevronLeft, ChevronRight, X } from 'lucide-react'
import { ONLINE_PLAY_EVENT, type OnlinePlayItem, type OnlinePlayerEventDetail } from '../lib/onlinePlayer'
import { streamUrl } from '../lib/stream'
import { cn } from '../lib/utils'

/**
 * 手机端在线播放浮层：接收 playOnlinePaths() 派发的队列，用 AvPlayer 的 /av/stream/{id}
 * 在浏览器内直接播放（不离开当前页面，关闭后保留页面筛选/滚动状态）。
 */
export function OnlinePlayerOverlay() {
  const [items, setItems] = useState<OnlinePlayItem[]>([])
  const [index, setIndex] = useState(0)
  const [error, setError] = useState('')
  const videoRef = useRef<HTMLVideoElement>(null)

  useEffect(() => {
    function onOpen(e: Event) {
      const detail = (e as CustomEvent<OnlinePlayerEventDetail>).detail
      if (!detail || !Array.isArray(detail.items) || detail.items.length === 0) return
      const start = Math.min(Math.max(detail.startIndex ?? 0, 0), detail.items.length - 1)
      setItems(detail.items)
      setIndex(start)
      setError('')
    }
    window.addEventListener(ONLINE_PLAY_EVENT, onOpen)
    return () => window.removeEventListener(ONLINE_PLAY_EVENT, onOpen)
  }, [])

  const open = items.length > 0
  const current = open ? items[Math.min(index, items.length - 1)] : null

  useEffect(() => {
    setError('')
  }, [index])

  useEffect(() => {
    if (!open) return
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') {
        e.preventDefault()
        e.stopPropagation()
        setItems([])
      } else if (e.key === 'ArrowRight' && index < items.length - 1) {
        e.preventDefault()
        setIndex(index + 1)
      } else if (e.key === 'ArrowLeft' && index > 0) {
        e.preventDefault()
        setIndex(index - 1)
      }
    }
    document.addEventListener('keydown', onKey, true)
    return () => document.removeEventListener('keydown', onKey, true)
  }, [open, index, items.length])

  // 切到下一项后主动尝试播放（部分移动浏览器不会自动触发 autoplay）
  useEffect(() => {
    if (!open || !current) return
    const v = videoRef.current
    if (v) {
      v.load()
      const p = v.play()
      if (p && typeof p.catch === 'function') p.catch(() => { /* 等待用户点视频控件播放 */ })
    }
  }, [open, current?.id])

  if (!open || !current) return null

  function close() {
    setItems([])
    setError('')
  }
  function prev() {
    if (index > 0) setIndex(index - 1)
  }
  function next() {
    if (index < items.length - 1) setIndex(index + 1)
  }

  return (
    <div
      className="fixed inset-0 z-[200] flex flex-col bg-black/95 backdrop-blur-sm"
      role="dialog"
      aria-modal="true"
      aria-label="在线播放"
    >
      <div className="flex shrink-0 items-center gap-2 border-b border-white/10 px-3 pb-2 pl-[calc(env(safe-area-inset-left)+0.75rem)] pr-[calc(env(safe-area-inset-right)+0.75rem)] pt-[calc(env(safe-area-inset-top)+0.5rem)] sm:px-4 sm:py-2">
        <button
          type="button"
          onClick={close}
          aria-label="关闭在线播放"
          title="关闭"
          className="inline-flex h-10 w-10 shrink-0 items-center justify-center rounded-lg text-[var(--text-secondary)] hover:bg-white/10 hover:text-white"
        >
          <X size={20} />
        </button>
        <div className="min-w-0 flex-1">
          <p className="truncate text-sm font-medium text-white" title={current.name}>{current.name}</p>
          <p className="text-xs text-[var(--text-muted)]">
            {items.length > 1 ? `${index + 1} / ${items.length} · 在线播放` : '在线播放'}
          </p>
        </div>
        {items.length > 1 && (
          <div className="flex shrink-0 items-center gap-1.5">
            <button
              type="button"
              onClick={prev}
              disabled={index <= 0}
              aria-label="上一个"
              title="上一个"
              className="inline-flex h-10 w-10 items-center justify-center rounded-lg border border-white/15 text-[var(--text-secondary)] hover:bg-white/10 hover:text-white disabled:opacity-35"
            >
              <ChevronLeft size={18} />
            </button>
            <button
              type="button"
              onClick={next}
              disabled={index >= items.length - 1}
              aria-label="下一个"
              title="下一个"
              className="inline-flex h-10 w-10 items-center justify-center rounded-lg border border-white/15 text-[var(--text-secondary)] hover:bg-white/10 hover:text-white disabled:opacity-35"
            >
              <ChevronRight size={18} />
            </button>
          </div>
        )}
      </div>

      <div className="flex min-h-0 flex-1 flex-col items-center justify-center gap-3 overflow-y-auto p-3 pb-[calc(env(safe-area-inset-bottom)+0.75rem)] sm:p-6">
        <div className="w-full max-w-5xl">
          {error ? (
            <div className="rounded-xl border border-[var(--danger)]/40 bg-[var(--bg-card)] px-4 py-8 text-center text-sm text-[var(--text)]">
              <p className="text-[var(--danger)]">{error}</p>
              <button
                type="button"
                onClick={() => {
                  setError('')
                  const v = videoRef.current
                  if (v) { v.load(); void v.play().catch(() => {}) }
                }}
                className="mt-4 inline-flex h-10 items-center justify-center rounded-lg border border-[var(--border)] px-4 text-sm text-[var(--text-secondary)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]"
              >
                重试
              </button>
            </div>
          ) : (
            <video
              key={current.id}
              ref={videoRef}
              src={streamUrl(current.id)}
              controls
              autoPlay
              playsInline
              preload="auto"
              controlsList="nodownload"
              className={cn('mx-auto max-h-[76dvh] w-full rounded-lg bg-black object-contain shadow-2xl')}
              onEnded={next}
              onError={() => setError('无法加载视频流：请确认文件仍然存在，且 AvPlayer 服务可用')}
            />
          )}
        </div>
        <p className="text-center text-xs text-[var(--text-muted)] sm:hidden">
          点视频右下角可全屏观看；如需横屏请开启屏幕旋转
        </p>
      </div>
    </div>
  )
}
