import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { Dices, Filter, ListPlus, RefreshCw, Search, Settings, X } from 'lucide-react'
import { avGet, avPost } from '../../api/avplayerApi'
import { avplayerOrigin } from '../../lib/avplayer'
import { streamUrl } from '../../lib/stream'
import { formatSize } from '../../lib/utils'
import { useHotkeys } from '../../lib/useHotkeys'
import { scrollPageToTop } from '../../lib/scrollTop'
import { copyText } from '../../lib/clipboard'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Spinner } from '../../components/ui/spinner'
import { Cover } from '../../components/Cover'
import { cn } from '../../lib/utils'
import { isChineseSubtitleName } from '../../lib/chineseSubtitle'
import { ChinesePill } from '../../components/ChinesePill'

interface AvVideo {
  id: number
  name: string
  filename: string
  ext: string
  size: number
  mtime: string
  folderIndex: number
  folderLabel: string
}

interface AvFolder {
  index: number
  label: string
  path: string
  count: number
}

interface AvCover {
  code: string
  title: string
  cover: string
}

const MIN_SIZE_FILTER = 500 * 1024 * 1024
const PAGE_SIZE = 100

type FolderSel = number | 'random' | null

export function AvPlayerPage() {
  const [folders, setFolders] = useState<AvFolder[]>([])
  const [videos, setVideos] = useState<AvVideo[]>([])
  const [covers, setCovers] = useState<Record<string, AvCover>>({})
  const [currentFolder, setCurrentFolder] = useState<FolderSel>(null)
  const [currentPage, setCurrentPage] = useState(1)
  const [totalPages, setTotalPages] = useState(1)
  const [totalVideos, setTotalVideos] = useState(0)
  const [searchQuery, setSearchQuery] = useState('')
  const [searching, setSearching] = useState(false)
  const [searchResults, setSearchResults] = useState<AvVideo[]>([])
  const [sizeFilter, setSizeFilter] = useState(false)
  const [randomPlaylist, setRandomPlaylist] = useState<AvVideo[]>([])
  const [playingId, setPlayingId] = useState<number | null>(null)
  const [toast, setToast] = useState('')
  const [loading, setLoading] = useState(false)
  const [busy, setBusy] = useState(false)
  const toastTimer = useRef<number | undefined>(undefined)

  const minSize = useCallback(() => (sizeFilter ? `&minSize=${MIN_SIZE_FILTER}` : ''), [sizeFilter])

  function showToast(msg: string) {
    setToast(msg)
    window.clearTimeout(toastTimer.current)
    toastTimer.current = window.setTimeout(() => setToast(''), 2200)
  }

  async function loadCovers(list: AvVideo[]) {
    if (list.length === 0) return
    try {
      const ids = list.slice(0, 300).map((v) => v.id)
      const res = await avPost<{ results: Record<string, AvCover> }>('/api/covers', { ids })
      setCovers((prev) => ({ ...prev, ...(res.results ?? {}) }))
    } catch {
      /* covers are best-effort */
    }
  }

  async function loadVideos(folder: FolderSel, page: number) {
    setLoading(true)
    try {
      const qs = folder === 'random' || folder === null
        ? `?page=${page}&pageSize=${PAGE_SIZE}${minSize()}`
        : `?folder=${folder}&page=${page}&pageSize=${PAGE_SIZE}${minSize()}`
      const res = await avGet<{ data: AvVideo[]; total: number; page: number; totalPages: number }>(
        `/api/videos${qs}`,
      )
      const list = res.data ?? []
      setVideos(list)
      setTotalVideos(res.total ?? 0)
      setTotalPages(res.totalPages ?? 1)
      setCurrentPage(res.page ?? 1)
      setSearching(false)
      setSearchResults([])
      setSearchQuery('')
      await loadCovers(list)
    } catch (e) {
      showToast((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  async function loadFolders() {
    try {
      const res = await avGet<AvFolder[]>(`/api/folders${minSize() ? `?minSize=${MIN_SIZE_FILTER}` : ''}`)
      setFolders(res ?? [])
    } catch {
      /* ignore */
    }
  }

  async function loadInitial() {
    setLoading(true)
    try {
      const [folderRes, videoRes] = await Promise.all([
        avGet<AvFolder[]>('/api/folders'),
        avGet<{ data: AvVideo[]; total: number; totalPages: number }>(`/api/videos?page=1&pageSize=${PAGE_SIZE}`),
      ])
      setFolders(folderRes ?? [])
      const list = videoRes.data ?? []
      setVideos(list)
      setTotalVideos(videoRes.total ?? 0)
      setTotalPages(videoRes.totalPages ?? 1)
      setCurrentPage(1)
      setCurrentFolder(null)
      setSearching(false)
      setSearchResults([])
      setSearchQuery('')
      await loadCovers(list)
    } catch (e) {
      showToast((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  async function doSearch() {
    const q = searchQuery.trim()
    if (!q) return
    setLoading(true)
    try {
      const res = await avGet<{ data: AvVideo[]; total: number }>(`/api/search?q=${encodeURIComponent(q)}${minSize()}`)
      const list = res.data ?? []
      setSearchResults(list)
      setSearching(true)
      setTotalVideos(res.total ?? 0)
      setCurrentFolder(null)
      await loadCovers(list)
    } catch (e) {
      showToast((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  async function clearSearch() {
    setSearchQuery('')
    setSearching(false)
    setSearchResults([])
    await loadVideos(currentFolder === 'random' ? null : currentFolder, 1)
  }

  async function doRandom() {
    setLoading(true)
    try {
      const res = await avGet<{ data: AvVideo[]; total: number }>(`/api/random?count=25${minSize()}`)
      const list = res.data ?? []
      setRandomPlaylist(list)
      setVideos(list)
      setTotalVideos(list.length)
      setCurrentFolder('random')
      setSearching(false)
      setSearchResults([])
      setSearchQuery('')
      await loadCovers(list)
    } catch (e) {
      showToast((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  async function toggleSizeFilter() {
    setSizeFilter((prev) => {
      const next = !prev
      return next
    })
    // 重新加载当前视图（用切换后的值）
    const next = !sizeFilter
    if (searching) {
      setLoading(true)
      try {
        const q = searchQuery.trim()
        const res = await avGet<{ data: AvVideo[]; total: number }>(
          `/api/search?q=${encodeURIComponent(q)}${next ? `&minSize=${MIN_SIZE_FILTER}` : ''}`,
        )
        const list = res.data ?? []
        setSearchResults(list)
        setTotalVideos(res.total ?? 0)
        await loadCovers(list)
      } catch (e) {
        showToast((e as Error).message)
      } finally {
        setLoading(false)
      }
    } else if (currentFolder === 'random') {
      await doRandom()
    } else {
      await loadVideos(currentFolder, 1)
    }
  }

  async function refresh() {
    setBusy(true)
    try {
      await avPost('/api/refresh')
      await loadInitial()
      showToast('已重新扫描')
    } catch (e) {
      showToast((e as Error).message)
    } finally {
      setBusy(false)
    }
  }

  function currentList(): AvVideo[] {
    if (searching) return searchResults
    return videos
  }

  function play(v: AvVideo) {
    setPlayingId(v.id)
  }

  function playNext() {
    if (playingId == null) return
    const list = currentList()
    const idx = list.findIndex((v) => v.id === playingId)
    if (idx >= 0 && idx < list.length - 1) {
      setPlayingId(list[idx + 1].id)
    } else if (idx === list.length - 1 && !searching && currentFolder !== 'random') {
      // 末位自动翻页
      const nextPage = currentPage + 1
      if (nextPage <= totalPages) {
        loadVideos(currentFolder, nextPage).then(() => setPlayingId(null))
      }
    }
  }

  function playPrev() {
    if (playingId == null) return
    const list = currentList()
    const idx = list.findIndex((v) => v.id === playingId)
    if (idx > 0) setPlayingId(list[idx - 1].id)
  }

  function copySingleM3u() {
    if (playingId == null) return
    const url = `${avplayerOrigin()}/api/playlist/${playingId}`
    copyText(url).then(
      (ok) => showToast(ok ? 'M3U 链接已复制' : '复制失败'),
      () => showToast('复制失败'),
    )
  }

  function m3uUrl(): string {
    const base = `${avplayerOrigin()}/api/playlist`
    if (searching) return `${base}/search?q=${encodeURIComponent(searchQuery.trim())}${minSize()}`
    if (currentFolder === 'random') return `${base}/random?count=25${minSize()}`
    if (currentFolder != null) return `${base}?folder=${currentFolder}${minSize()}`
    return `${base}${minSize()}`
  }

  useEffect(() => {
    loadInitial()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useHotkeys(
    {
      Escape: () => setPlayingId(null),
      ArrowRight: () => playNext(),
      ArrowLeft: () => playPrev(),
    },
    playingId != null,
  )

  const prevAvPageRef = useRef(currentPage)
  useEffect(() => {
    if (prevAvPageRef.current !== currentPage) {
      prevAvPageRef.current = currentPage
      scrollPageToTop()
    }
  }, [currentPage])

  useHotkeys(
    {
      PageUp: () => { if (!searching && currentFolder !== 'random' && currentPage > 1) void loadVideos(currentFolder, currentPage - 1) },
      PageDown: () => { if (!searching && currentFolder !== 'random' && currentPage < totalPages) void loadVideos(currentFolder, currentPage + 1) },
    },
    playingId == null,
  )

  const playing = useMemo(() => currentList().find((v) => v.id === playingId) ?? null, [currentList, playingId])

  const statsText = searching
    ? `搜索结果：共 ${totalVideos} 个`
    : `共 ${totalVideos} 个 · 第 ${currentPage}/${totalPages} 页`

  return (
    <div className="flex flex-1 flex-col overflow-hidden">
      {/* 工具栏 */}
      <div className="flex flex-wrap items-center gap-2 border-b border-[var(--border)] bg-[var(--bg-card)] px-4 py-2.5">
        <Input
          value={searchQuery}
          onChange={(e) => setSearchQuery(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229 && !e.ctrlKey && !e.metaKey) doSearch()
          }}
          placeholder="输入番号前缀（如 VDD），多行/逗号批量查找…"
          className="min-w-0 flex-1 basis-full sm:basis-auto sm:min-w-[260px]"
        />
        <Button onClick={doSearch} disabled={loading || !searchQuery.trim()}>
          <Search size={15} /> 搜索
        </Button>
        {searching && (
          <Button variant="outline" onClick={clearSearch}>
            <X size={15} /> 清除
          </Button>
        )}
        <Button variant="outline" onClick={refresh} disabled={busy}>
          <RefreshCw size={15} className={busy ? 'animate-spin' : ''} /> 刷新
        </Button>
        <Button variant="secondary" onClick={doRandom} disabled={loading}>
          <Dices size={15} /> 随机25
        </Button>
        <a href={m3uUrl()} target="_blank" rel="noreferrer" className="inline-flex">
          <Button variant="secondary">
            <ListPlus size={15} /> M3U
          </Button>
        </a>
        <Button
          variant={sizeFilter ? 'default' : 'outline'}
          onClick={toggleSizeFilter}
          title="只显示 >500MB 的文件"
        >
          <Filter size={15} /> &gt;500MB
        </Button>
        <Link to="/config" className="inline-flex">
          <Button variant="outline" title="配置中心（驱动器/文件夹）">
            <Settings size={15} /> 配置
          </Button>
        </Link>
        <span className="ml-auto hidden text-xs text-[var(--text-muted)] sm:block">
          LAN：{typeof window !== 'undefined' ? window.location.host : ''}
        </span>
      </div>

      {/* 文件夹标签 */}
      <div className="flex gap-1.5 overflow-x-auto scroll-x border-b border-[var(--border)] px-4 py-2">
        <Tab
          active={currentFolder === null && !searching}
          onClick={() => loadVideos(null, 1)}
        >
          全部
        </Tab>
        {folders.map((f) => (
          <Tab key={f.index} active={currentFolder === f.index && !searching} onClick={() => loadVideos(f.index, 1)}>
            {f.label}
            {f.count ? ` (${f.count})` : ''}
          </Tab>
        ))}
        {randomPlaylist.length > 0 && (
          <Tab active={currentFolder === 'random'} onClick={() => setCurrentFolder('random')}>
            🎲 随机25
          </Tab>
        )}
      </div>

      {/* 统计条 */}
      <div className="px-4 py-2 text-xs text-[var(--text-muted)]">{statsText}</div>

      {/* 内容区 */}
      <div className="flex-1 overflow-y-auto px-4 pb-6">
        {loading && (
          <div className="flex justify-center py-12">
            <Spinner className="h-6 w-6" />
          </div>
        )}
        {!loading && currentList().length === 0 && (
          <div className="py-16 text-center text-sm text-[var(--text-muted)]">没有找到视频文件</div>
        )}
        <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-4 xl:grid-cols-6">
          {currentList().map((v) => (
            <VideoCard
              key={v.id}
              video={v}
              cover={covers[String(v.id)]}
              onClick={() => play(v)}
            />
          ))}
        </div>

        {/* 分页 */}
        {!searching && currentFolder !== 'random' && totalPages > 1 && (
          <div className="mt-5 flex flex-wrap items-center justify-center gap-1.5">
            <PageButton label="«" disabled={currentPage <= 1} onClick={() => loadVideos(currentFolder, 1)} />
            <PageButton label="‹" disabled={currentPage <= 1} onClick={() => loadVideos(currentFolder, currentPage - 1)} />
            {pageWindow(currentPage, totalPages).map((p, i) =>
              p === '…' ? (
                <span key={`e${i}`} className="px-1 text-xs text-[var(--text-muted)]">…</span>
              ) : (
                <PageButton
                  key={p}
                  label={String(p)}
                  active={p === currentPage}
                  onClick={() => loadVideos(currentFolder, p as number)}
                />
              ),
            )}
            <PageButton label="›" disabled={currentPage >= totalPages} onClick={() => loadVideos(currentFolder, currentPage + 1)} />
            <PageButton label="»" disabled={currentPage >= totalPages} onClick={() => loadVideos(currentFolder, totalPages)} />
          </div>
        )}
      </div>

      {/* 播放器浮层 */}
      {playing && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/80 p-3 sm:p-4" onClick={() => setPlayingId(null)}>
          <div
            className="flex max-h-[calc(100dvh-1.5rem)] w-full max-w-4xl flex-col overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-card)] sm:max-h-full"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[var(--border)] px-3 py-2 sm:px-4">
              <div className="min-w-0">
                <p className="truncate text-sm font-medium">{playing.name}</p>
                {playing.folderLabel && (
                  <p className="text-xs text-[var(--text-muted)]">{playing.folderLabel} · {formatSize(playing.size)}</p>
                )}
              </div>
              <div className="flex shrink-0 items-center gap-1">
                <Button size="sm" variant="outline" onClick={playPrev}>⏮</Button>
                <Button size="sm" variant="outline" onClick={playNext}>⏭</Button>
                <Button size="sm" variant="outline" onClick={copySingleM3u}>M3U</Button>
                <Button size="sm" variant="outline" onClick={() => setPlayingId(null)}><X size={15} /></Button>
              </div>
            </div>
            <video
              className="aspect-video w-full bg-black object-contain"
              src={streamUrl(playing.id)}
              controls
              autoPlay
              controlsList="nodownload"
              onEnded={playNext}
            />
          </div>
        </div>
      )}

      {/* Toast */}
      {toast && (
        <div className="fixed bottom-[calc(1.5rem+env(safe-area-inset-bottom))] left-1/2 z-50 max-w-[calc(100vw-2rem)] -translate-x-1/2 rounded-lg bg-[var(--accent)] px-4 py-2 text-center text-sm text-white shadow-lg">
          {toast}
        </div>
      )}
    </div>
  )
}

function Tab({ active, onClick, children }: { active: boolean; onClick: () => void; children: React.ReactNode }) {
  return (
    <button
      type="button"
      onClick={onClick}
      className={cn(
        'shrink-0 rounded-full px-3.5 py-2 text-xs transition-colors md:py-1.5',
        active
          ? 'bg-[var(--accent)] text-white'
          : 'bg-[var(--bg-hover)] text-[var(--text-muted)] hover:text-[var(--text)]',
      )}
    >
      {children}
    </button>
  )
}

function VideoCard({ video, cover, onClick }: { video: AvVideo; cover?: AvCover; onClick: () => void }) {
  const code = cover?.code ?? ''
  const coverSrc = cover?.cover
    ? (cover.cover.startsWith('/') ? `${avplayerOrigin()}${cover.cover}` : cover.cover)
    : ''
  return (
    <div
      onClick={onClick}
      className="group cursor-pointer overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-card)] transition-colors hover:border-[var(--accent)]"
    >
      <div className="relative aspect-video w-full overflow-hidden bg-[var(--bg-hover)]">
        <Cover
          url={coverSrc}
          promptText="需要补封面"
          className="h-full w-full object-cover transition-transform group-hover:scale-105"
        />
        <span className="absolute right-1.5 top-1.5 rounded bg-black/60 px-1.5 py-0.5 text-[10px] text-white">
          {video.ext?.toUpperCase()}
        </span>
      </div>
      <div className="p-2">
        <div className="flex min-w-0 items-center gap-1.5">
          <p className="truncate text-xs font-medium text-[var(--text)]" title={video.name}>{video.name}</p>
          {isChineseSubtitleName(video.filename || video.name) && <ChinesePill />}
        </div>
        <p className="mt-0.5 flex items-center justify-between text-[10px] text-[var(--text-muted)]">
          <span>{formatSize(video.size)}</span>
          {code && <span className="text-[var(--accent)]">{code}</span>}
        </p>
        {video.folderLabel && <p className="mt-0.5 truncate text-[10px] text-[var(--text-muted)]">{video.folderLabel}</p>}
      </div>
    </div>
  )
}

function PageButton({
  label,
  onClick,
  active,
  disabled,
}: {
  label: string
  onClick: () => void
  active?: boolean
  disabled?: boolean
}) {
  return (
    <button
      type="button"
      onClick={onClick}
      disabled={disabled}
      className={cn(
        'h-8 min-w-8 rounded-lg px-2 text-xs transition-colors disabled:cursor-not-allowed disabled:opacity-40',
        active ? 'bg-[var(--accent)] text-white' : 'bg-[var(--bg-hover)] text-[var(--text-muted)] hover:text-[var(--text)]',
      )}
    >
      {label}
    </button>
  )
}

/** 7 键分页窗口（首尾 + 省略号）。 */
function pageWindow(current: number, total: number): Array<number | '…'> {
  if (total <= 7) return Array.from({ length: total }, (_, i) => i + 1)
  const set = new Set<number>([1, total, current - 1, current, current + 1])
  const sorted = [...set].filter((p) => p >= 1 && p <= total).sort((a, b) => a - b)
  const out: Array<number | '…'> = []
  let prev = 0
  for (const p of sorted) {
    if (prev && p - prev > 1) out.push('…')
    out.push(p)
    prev = p
  }
  return out
}
