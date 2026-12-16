import { useEffect, useState, type MouseEvent } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { ArrowLeft, Check, Copy, Plus } from 'lucide-react'
import { get, post } from '../../api/client'
import { Button } from '../../components/ui/button'
import { Spinner } from '../../components/ui/spinner'
import { Pill } from '../../components/ui/pill'
import { javCoverUrl } from '../../lib/javCover'
import { cn, formatSize } from '../../lib/utils'
import { copyText } from '../../lib/clipboard'

interface MagnetInfo {
  id: number
  magnetUrl: string
  fileSize: string | null
  fileSizeBytes: number
}

interface VideoWithMagnets {
  videoId: number
  code: string
  title: string
  actors: string[]
  coverImage: string | null
  magnets: MagnetInfo[]
  hasLocalFile: boolean
  site?: number | null
}

type Filter = 'all' | 'local' | 'remote'

const FILTERS: { key: Filter; label: string }[] = [
  { key: 'all', label: '全部' },
  { key: 'local', label: '本地已有' },
  { key: 'remote', label: '本地没有' },
]

export function TaskDetailsPage() {
  const { taskId } = useParams()
  const navigate = useNavigate()
  const [videos, setVideos] = useState<VideoWithMagnets[]>([])
  const [filter, setFilter] = useState<Filter>('all')
  // 独立单选开关：选中后隐藏番号含 VR 的 AV（与 filter 分组互不干扰）
  const [hideVr, setHideVr] = useState(false)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [copied, setCopied] = useState<number | null>(null)
  // 每个 AV 当前选中的 magnetId；缺失 = 未选
  const [selected, setSelected] = useState<Record<number, number>>({})
  // 跨 AV 批量复制成功的反馈
  const [bulkCopiedAt, setBulkCopiedAt] = useState(0)
  // 「去115」：页面加载后读取 Redis 中的 115 索引（后端后台定时扫描，不实时查 115）；
  // 开关只做过滤、即时生效，不再每次切换都联网重查
  const [hideIn115, setHideIn115] = useState(false)
  const [in115Codes, setIn115Codes] = useState<Set<string>>(new Set())
  const [d115Checking, setD115Checking] = useState(false)
  // 「添加115」批量提交反馈
  const [d115Adding, setD115Adding] = useState(false)
  const [d115AddMsg, setD115AddMsg] = useState('')

  // 115 已有核查：视频到位后后台预取一次（不再依赖 hideIn115），切开关保持结果
  useEffect(() => {
    let alive = true
    const codes = videos.map((v) => v.code).filter(Boolean)
    if (codes.length === 0) return () => { alive = false }
    setD115Checking(true)
    post<{ ok: boolean; existing?: string[] }>('/api/d115/exists', { codes })
      .then((d) => {
        if (alive) setIn115Codes(new Set((d?.existing ?? []).map((c) => c.toUpperCase())))
      })
      .catch(() => { if (alive) setIn115Codes(new Set()) })
      .finally(() => { if (alive) setD115Checking(false) })
    return () => { alive = false }
  }, [videos])

  // 重新读取 Redis 中的 115 索引（不触发同步）；「去115」关闭时也能看各卡片上的「已在115」角标
  async function refreshIn115() {
    const codes = videos.map((v) => v.code).filter(Boolean)
    if (codes.length === 0) return
    setD115Checking(true)
    try {
      const d = await post<{ ok: boolean; existing?: string[] }>('/api/d115/exists', { codes })
      setIn115Codes(new Set((d?.existing ?? []).map((c) => c.toUpperCase())))
    } catch {
      setIn115Codes(new Set())
    } finally {
      setD115Checking(false)
    }
  }

  // 后端已把每个番号合并成一条记录（磁力跨来源合并、按文件大小倒序、无磁力者不返回）；
  // 前端直接在此渲染，无需按来源分组/切源。
  const shown = videos.filter(
    (v) =>
      !(hideVr && /VR/i.test(v.code)) &&
      (filter === 'all' || (filter === 'local' ? v.hasLocalFile : !v.hasLocalFile)) &&
      !(hideIn115 && in115Codes.has(v.code.toUpperCase())),
  )

  useEffect(() => {
    let alive = true
    setLoading(true)
    get<VideoWithMagnets[]>(`/api/tasks/${taskId}/videos`)
      .then((data) => {
        if (alive) setVideos(data ?? [])
      })
      .catch((e) => {
        if (alive) setError((e as Error).message)
      })
      .finally(() => {
        if (alive) setLoading(false)
      })
    return () => {
      alive = false
    }
  }, [taskId])

  async function copyMagnet(url: string, id: number) {
    if (!url) return
    setCopied(id)
    await copyText(url)
    window.setTimeout(() => setCopied(null), 1500)
  }

  // 点封面选中第一个磁力；点磁力行选中那一个；再点同一个则取消（同 AV 内单选互斥）
  function selectMagnet(videoId: number, magnetId: number) {
    setSelected((prev) => {
      const next = { ...prev }
      if (next[videoId] === magnetId) {
        delete next[videoId]
      } else {
        next[videoId] = magnetId
      }
      return next
    })
  }

  function onCoverClick(v: VideoWithMagnets) {
    const first = v.magnets[0]
    if (!first) return
    selectMagnet(v.videoId, first.id)
  }

  function onMagnetRowClick(videoId: number, magnetId: number, e: MouseEvent) {
    // 行内 "复制" 按钮 / 链接不要触发切换
    e.stopPropagation()
    selectMagnet(videoId, magnetId)
  }

  async function onCopySelected() {
    // 遍历所有 selected（不限于当前筛选后的 shown），保证选中的磁力一条不漏
    const urls: string[] = []
    for (const [videoIdStr, magnetId] of Object.entries(selected)) {
      const v = videos.find((x) => x.videoId === Number(videoIdStr))
      if (!v) continue
      const m = v.magnets.find((x) => x.id === magnetId)
      if (m?.magnetUrl) urls.push(m.magnetUrl)
    }
    if (urls.length === 0) return
    // 每个磁力链接之间空一行
    await copyText(urls.join('\n\n'))
    setBulkCopiedAt(Date.now())
    window.setTimeout(() => setBulkCopiedAt(0), 1500)
  }

  // 收集所有选中磁力链接（与复制一致），提交给 115 离线任务
  function selectedMagnetUrls(): string[] {
    const urls: string[] = []
    for (const [videoIdStr, magnetId] of Object.entries(selected)) {
      const v = videos.find((x) => x.videoId === Number(videoIdStr))
      if (!v) continue
      const m = v.magnets.find((x) => x.id === magnetId)
      if (m?.magnetUrl) urls.push(m.magnetUrl)
    }
    return urls
  }

  async function onAddTo115() {
    const urls = selectedMagnetUrls()
    if (urls.length === 0) return
    setD115Adding(true)
    setD115AddMsg('')
    try {
      const d = await post<{ ok: boolean; msg?: string; count?: number; wpPathId?: string }>('/api/d115/offline', { urls })
      if (d?.ok) setD115AddMsg(`已添加到115 ${d.count ?? urls.length} 条`)
      else setD115AddMsg(d?.msg ?? '添加失败')
    } catch (e) {
      setD115AddMsg((e as Error).message)
    } finally {
      setD115Adding(false)
      window.setTimeout(() => setD115AddMsg(''), 3000)
    }
  }

  const selectedCount = Object.keys(selected).length

  return (
    <div className="p-6">
      <div className="flex items-center gap-2">
        <Button variant="ghost" size="sm" onClick={() => navigate('/crawler/tasks')}>
          <ArrowLeft size={15} /> 返回
        </Button>
        <h1 className="text-xl font-semibold">任务 #{taskId}</h1>
      </div>

      <div className="mt-4 flex flex-wrap items-center gap-3">
        <div className="flex flex-wrap gap-1.5">
          {FILTERS.map((f) => (
            <button
              key={f.key}
              onClick={() => setFilter(f.key)}
              className={cn(
                'rounded-full px-3.5 py-1.5 text-xs transition-colors',
                filter === f.key
                  ? 'bg-[var(--accent)] text-white'
                  : 'bg-[var(--bg-hover)] text-[var(--text-muted)] hover:text-[var(--text)]',
              )}
            >
              {f.label}
            </button>
          ))}
        </div>

        {/* 独立单选开关：与上方按钮分组互不干扰 */}
        <div className="h-4 w-px bg-[var(--border)]" />
        <label
          className={cn(
            'flex cursor-pointer select-none items-center gap-1.5 text-xs transition-colors',
            hideVr ? 'text-[var(--accent)]' : 'text-[var(--text-muted)]',
          )}
          title="隐藏番号里带 VR 的 AV"
        >
          <input
            type="radio"
            name="hide-vr"
            checked={hideVr}
            onClick={() => setHideVr((v) => !v)}
            onChange={() => {}}
            className="h-3.5 w-3.5 cursor-pointer accent-[var(--accent)]"
          />
          去VR
        </label>

        {/* 独立单选开关：隐藏已在 115 中的 AV（与 filter / 去VR 互不干扰）。结果在页面加载后后台预查 */}
        <label
          className={cn(
            'flex cursor-pointer select-none items-center gap-1.5 text-xs transition-colors',
            hideIn115 ? 'text-[var(--accent)]' : 'text-[var(--text-muted)]',
          )}
          title="隐藏已在 115 网盘中存在的 AV（自动后台核验，切开关即时生效）"
        >
          <input
            type="radio"
            name="hide-in115"
            checked={hideIn115}
            onClick={() => setHideIn115((v) => !v)}
            onChange={() => {}}
            className="h-3.5 w-3.5 cursor-pointer accent-[var(--accent)]"
          />
          去115
        </label>
        {d115Checking ? (
          <span className="flex items-center gap-1 text-xs text-[var(--text-muted)]" title="正在后台核对 115 已有番号">
            <Spinner className="h-3 w-3" />
            115 核查中…
          </span>
        ) : in115Codes.size > 0 ? (
          <span className="text-xs text-[var(--text-muted)]">已在115 {in115Codes.size} 个</span>
        ) : null}
        <button
          type="button"
          onClick={refreshIn115}
          disabled={d115Checking}
          className="cursor-pointer text-xs text-[var(--text-muted)] transition-colors hover:text-[var(--accent)] disabled:cursor-default disabled:opacity-50"
          title="重新读取 Redis 中的 115 索引（后台每 2 小时扫描更新，不实时查询 115）"
        >
          {d115Checking ? '核查中…' : '刷新115核验'}
        </button>
      </div>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {loading && (
        <div className="mt-6 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {/* 悬浮按钮组：仅在有选中磁力时显示 */}
      {selectedCount > 0 && (
        <div className="fixed right-6 top-20 z-40 flex items-center gap-2">
          <button
            type="button"
            onClick={onCopySelected}
            className="flex items-center gap-1.5 rounded-full bg-[var(--accent)] px-4 py-2 text-sm font-medium text-white shadow-lg transition-opacity hover:opacity-90"
            title="复制所有选中磁力到剪贴板"
          >
            {bulkCopiedAt > 0 ? <Check size={14} /> : <Copy size={14} />}
            {bulkCopiedAt > 0 ? `已复制 ${selectedCount}` : `复制选中（${selectedCount}）`}
          </button>

          {/* 添加115：把选中磁力直接按默认目录提交到 115 离线任务 */}
          <button
            type="button"
            onClick={onAddTo115}
            disabled={d115Adding}
            className="flex items-center gap-1.5 rounded-full bg-[color-mix(in_srgb,var(--success)_85%,black)] px-4 py-2 text-sm font-medium text-white shadow-lg transition-opacity hover:opacity-90 disabled:opacity-60"
            title="把选中的磁力链接按默认目录添加到 115 离线下载任务"
          >
            <Plus size={14} />
            {d115Adding ? '添加中…' : `添加115（${selectedCount}）`}
          </button>
        </div>
      )}
      {d115AddMsg && (
        <div className="fixed bottom-6 left-1/2 z-40 -translate-x-1/2 rounded-full bg-[var(--bg-card)] px-4 py-2 text-sm text-[var(--text)] shadow-lg ring-1 ring-[var(--border)]">
          {d115AddMsg}
        </div>
      )}

      {!loading && (
        <>
          <p className="mt-4 text-xs text-[var(--text-muted)]">
            共 {shown.length} 个番号
            {hideIn115 && in115Codes.size > 0 ? `（已隐藏在 115：${in115Codes.size} 个）` : ''}
          </p>
          <div className="mt-3 grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-4 xl:grid-cols-6">
            {shown.map((v) => {
              const isSelected = selected[v.videoId] != null
              return (
                <div
                  key={v.videoId}
                  className={cn(
                    'overflow-hidden rounded-xl border bg-[var(--bg-card)] transition-all',
                    isSelected
                      ? 'border-[var(--accent)] ring-2 ring-[var(--accent)]/40'
                      : 'border-[var(--border)]',
                  )}
                >
                  <div
                    className={cn(
                      'relative aspect-video w-full overflow-hidden bg-[var(--bg-hover)]',
                      v.magnets[0] && 'cursor-pointer hover:opacity-80',
                    )}
                    onClick={() => onCoverClick(v)}
                    title={v.magnets[0] ? '点击选中/取消第一个磁力' : '该视频无磁力'}
                  >
                    {v.coverImage ? (
                      <img
                        src={javCoverUrl(v.coverImage, v.code)}
                        alt=""
                        loading="lazy"
                        className="h-full w-full object-cover"
                      />
                    ) : (
                      <div className="flex h-full w-full items-center justify-center text-2xl text-[var(--text-muted)]">
                        🎬
                      </div>
                    )}
                    <div className="absolute left-1.5 top-1.5 flex flex-col gap-1">
                      {v.hasLocalFile && <Pill tone="accent">本地</Pill>}
                      {in115Codes.has(v.code.toUpperCase()) && <Pill tone="green">已在115</Pill>}
                    </div>
                    {isSelected && (
                      <div className="absolute right-1.5 top-1.5 flex h-5 w-5 items-center justify-center rounded-full bg-[var(--accent)] text-[11px] font-bold text-white shadow">
                        ✓
                      </div>
                    )}
                  </div>
                  <div className="p-2">
                    <p className="truncate text-xs font-medium text-[var(--accent)]">{v.code}</p>
                    <p className="mt-0.5 line-clamp-2 text-xs text-[var(--text-muted)]" title={v.title}>
                      {v.title}
                    </p>
                    {v.actors?.length > 0 && (
                      <p className="mt-0.5 truncate text-[10px] text-[var(--text-muted)]">{v.actors.join(' / ')}</p>
                    )}
                    {v.magnets.length > 0 && (
                      <div className="mt-2 space-y-1">
                        {v.magnets.slice(0, 3).map((m, idx) => {
                          const isThisSelected = selected[v.videoId] === m.id
                          return (
                            <div
                              key={m.id}
                              onClick={(e) => onMagnetRowClick(v.videoId, m.id, e)}
                              className={cn(
                                'flex cursor-pointer items-center justify-between gap-1 rounded px-1.5 py-1 transition-colors',
                                isThisSelected
                                  ? 'bg-[var(--accent)]/25 ring-2 ring-[var(--accent)]'
                                  : 'bg-[var(--bg-hover)] hover:bg-[var(--border)]',
                              )}
                              title={isThisSelected ? '点击取消选中' : '点击选中此磁力'}
                            >
                              <span className="flex min-w-0 items-center gap-1.5">
                                <span
                                  className={cn(
                                    'flex h-4 w-4 shrink-0 items-center justify-center rounded-full text-[9px] font-bold',
                                    isThisSelected
                                      ? 'bg-[var(--accent)] text-white'
                                      : 'bg-[var(--border)] text-[var(--text-muted)]',
                                  )}
                                >
                                  {idx + 1}
                                </span>
                                <span className="truncate text-[10px] text-[var(--text-muted)]">
                                  {m.fileSize ?? formatSize(m.fileSizeBytes)}
                                </span>
                              </span>
                              <button
                                className="shrink-0 rounded px-1 text-[10px] text-[var(--accent)] hover:bg-[var(--accent)]/10 hover:underline"
                                onClick={(e) => {
                                  e.stopPropagation()
                                  copyMagnet(m.magnetUrl, m.id)
                                }}
                              >
                                {copied === m.id ? '已复制' : '复制'}
                              </button>
                            </div>
                          )
                        })}
                        {v.magnets.length > 3 && (
                          <p className="text-[10px] text-[var(--text-muted)]">+{v.magnets.length - 3} 更多</p>
                        )}
                      </div>
                    )}
                  </div>
                </div>
              )
            })}
          </div>
          {shown.length === 0 && <p className="py-16 text-center text-sm text-[var(--text-muted)]">该筛选下暂无视频</p>}
        </>
      )}
    </div>
  )
}
