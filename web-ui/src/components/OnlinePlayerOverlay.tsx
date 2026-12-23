import { useEffect, useRef, useState } from 'react'
import { ChevronLeft, ChevronRight, X } from 'lucide-react'
import {
  ONLINE_PLAY_EVENT,
  cancelOnlinePlay,
  type OnlinePlayItem,
  type OnlinePlayerEventDetail,
} from '../lib/onlinePlayer'
import { streamUrl } from '../lib/stream'
import { Spinner } from './ui/spinner'
import { cn } from '../lib/utils'

/**
 * 手机端在线播放浮层：接收 playOnlinePaths() 派发的队列，用 AvPlayer 的 /av/stream/{id}
 * 在浏览器内直接播放（不离开当前页面，关闭后保留页面筛选/滚动状态）。
 *
 * 点击播放后立即进入「解析文件路径…」加载态（不等待网络请求），
 * 解析完成即显示视频控件并展示「正在加载视频流…」缓冲指示，避免大文件/慢网络下看起来无反应。
 */
export function OnlinePlayerOverlay() {
  const [items, setItems] = useState<OnlinePlayItem[]>([])
  const [index, setIndex] = useState(0)
  const [pending, setPending] = useState(false)
  const [pendingTitle, setPendingTitle] = useState('在线播放')
  const [error, setError] = useState('')
  const [buffering, setBuffering] = useState(false)
  const videoRef = useRef<HTMLVideoElement>(null)
  const itemsRef = useRef<OnlinePlayItem[]>([])
  const indexRef = useRef(0)
  itemsRef.current = items
  indexRef.current = index

  useEffect(() => {
    function onEvent(e: Event) {
      const detail = (e as CustomEvent<OnlinePlayerEventDetail>).detail
      if (!detail) return
      if (detail.cancel) {
        setItems([])
        setPending(false)
        setError('')
        setBuffering(false)
        return
      }
      if (detail.pending) {
        // 立即弹出加载态：标题已知，等待路径解析
        setPending(true)
        setPendingTitle(detail.title || '在线播放')
        setItems([])
        setIndex(0)
        setError('')
        setBuffering(false)
        return
      }
      if (Array.isArray(detail.items) && detail.items.length > 0) {
        setPending(false)
        setError('')
        // 队列先后到达（先首项、后补全）：保持当前正在播放的条目不被重置
        const prev = itemsRef.current
        if (prev.length > 0) {
          const curId = prev[Math.min(indexRef.current, prev.length - 1)]?.id
          const found = detail.items.findIndex((x) => x.id === curId)
          if (found >= 0) {
            setItems(detail.items)
            setIndex(found)
            return
          }
        }
        setItems(detail.items)
        setIndex(0)
        setBuffering(true)
      }
    }
    window.addEventListener(ONLINE_PLAY_EVENT, onEvent)
    return () => window.removeEventListener(ONLINE_PLAY_EVENT, onEvent)
  }, [])

  const open = pending || items.length > 0
  const current = !pending && items.length > 0 ? items[Math.min(index, items.length - 1)] : null
  const isIosDevice = typeof navigator !== 'undefined' && /iPhone|iPad|iPod/i.test(navigator.userAgent)
  const isMkv = /\.mkv$/i.test(current?.filename || current?.name || '')

  useEffect(() => {
    setError('')
    setBuffering(true)
  }, [index])

  useEffect(() => {
    if (!open) return
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') {
        e.preventDefault()
        e.stopPropagation()
        cancelOnlinePlay()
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

  // 切到下一项后主动尝试播放（部分移动浏览器不会自动触发 autoplay）。
  // 不在挂载后立刻 load()，避免与 autoPlay 的首次请求重复导致起播变慢。
  useEffect(() => {
    if (!open || !current) return
    const v = videoRef.current
    if (v && v.paused) {
      const p = v.play()
      if (p && typeof p.catch === 'function') p.catch(() => { /* 等待用户点视频控件播放 */ })
    }
  }, [open, current?.id])

  if (!open) return null

  function close() {
    cancelOnlinePlay()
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
          <p className="truncate text-sm font-medium text-white" title={current?.name || pendingTitle}>
            {current?.name || pendingTitle}
          </p>
          <p className="text-xs text-[var(--text-muted)]">
            {pending
              ? '正在解析文件路径…'
              : items.length > 1
                ? `${index + 1} / ${items.length} · 在线播放`
                : '在线播放'}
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
        {pending ? (
          <div className="flex flex-col items-center gap-3 py-16 text-center text-sm text-[var(--text-secondary)]">
            <Spinner className="h-8 w-8" />
            <span>正在打开在线播放…</span>
            <span className="max-w-xs text-xs text-[var(--text-muted)]">正在解析文件路径，马上开始加载视频流</span>
          </div>
        ) : (
          <>
            <div className="relative w-full max-w-5xl">
              {error ? (
                <div className="rounded-xl border border-[var(--danger)]/40 bg-[var(--bg-card)] px-4 py-8 text-center text-sm text-[var(--text)]">
                  <p className="text-[var(--danger)]">{error}</p>
                  <button
                    type="button"
                    onClick={() => {
                      setError('')
                      setBuffering(true)
                      const v = videoRef.current
                      if (v) { v.load(); void v.play().catch(() => {}) }
                    }}
                    className="mt-4 inline-flex h-10 items-center justify-center rounded-lg border border-[var(--border)] px-4 text-sm text-[var(--text-secondary)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]"
                  >
                    重试
                  </button>
                </div>
              ) : (
                <>
                  <video
                    key={current?.id}
                    ref={videoRef}
                    src={current ? streamUrl(current.id) : undefined}
                    controls
                    autoPlay
                    playsInline
                    preload="auto"
                    controlsList="nodownload"
                    className={cn('mx-auto max-h-[76dvh] w-full rounded-lg bg-black object-contain shadow-2xl')}
                    onCanPlay={() => setBuffering(false)}
                    onPlaying={() => setBuffering(false)}
                    onWaiting={() => setBuffering(true)}
                    onEnded={next}
                    onError={() => {
                      setBuffering(false)
                      setError('无法加载视频流：请确认文件仍然存在，且 AvPlayer 服务可用（部分 MKV 编码可能不被手机浏览器支持）')
                    }}
                  />
                  {buffering && (
                    <div className="pointer-events-none absolute inset-x-0 top-1/2 flex -translate-y-1/2 flex-col items-center gap-2 text-center text-sm text-white drop-shadow">
                      <Spinner className="h-8 w-8" />
                      <span>正在加载视频流…</span>
                      <span className="max-w-xs text-xs text-white/75">
                        {isIosDevice && isMkv
                          ? 'iOS Safari 对 MKV 容器支持有限，若长时间无法播放请改用 VLC / Infuse（Jellyfin）'
                          : '大文件经 Tailscale/外网首次缓冲可能需要数秒'}
                      </span>
                    </div>
                  )}
                </>
              )}
            </div>
            <p className="text-center text-xs text-[var(--text-muted)] sm:hidden">
              点视频右下角可全屏观看；如需横屏请开启屏幕旋转
            </p>
          </>
        )}
      </div>
    </div>
  )
}
