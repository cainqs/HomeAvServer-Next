import { useEffect, useRef, useState, type MouseEvent } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { ArrowLeft, Check, Copy, Plus, Trash2 } from 'lucide-react'
import { get, post, put } from '../../api/client'
import { Button } from '../../components/ui/button'
import { Spinner } from '../../components/ui/spinner'
import { Pill } from '../../components/ui/pill'
import { javCoverUrl } from '../../lib/javCover'
import { cn, formatSize } from '../../lib/utils'
import { copyText } from '../../lib/clipboard'
import { confirmDialog } from '../../lib/confirm'
import { useHotkeys } from '../../lib/useHotkeys'
import { scrollPageToTop } from '../../lib/scrollTop'
import { showGlobalToast } from '../../lib/toast'
import { mergeTaskVideoLists, type MagnetInfo, type VideoWithMagnets } from '../../lib/taskMerge'

type Filter = 'all' | 'local' | 'remote'

const FILTERS: { key: Filter; label: string }[] = [
  { key: 'all', label: '全部' },
  { key: 'local', label: '本地已有' },
  { key: 'remote', label: '本地没有' },
]

export function TaskDetailsPage({ taskId: propTaskId, taskIds: propTaskIds, embedded = false, onDeleted, active = true }: { taskId?: string; taskIds?: number[]; embedded?: boolean; onDeleted?: () => void; active?: boolean } = {}) {
  const params = useParams()
  const taskId = propTaskId ?? params.taskId
  const normalizedTaskIds = Array.from(new Set(
    (propTaskIds?.length ? propTaskIds : [Number(taskId)])
      .map(Number)
      .filter((n) => Number.isInteger(n) && n > 0),
  ))
  const taskIdsKey = normalizedTaskIds.join(',')
  const isMerged = normalizedTaskIds.length > 1
  const navigate = useNavigate()
  const [videos, setVideos] = useState<VideoWithMagnets[]>([])
  const [filter, setFilter] = useState<Filter>('remote')
  // 独立复选开关：选中后隐藏番号含 VR 的 AV（可与去115及 filter 分组同时生效）
  const [hideVr, setHideVr] = useState(true)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [copied, setCopied] = useState<number | null>(null)
  const [deleting, setDeleting] = useState(false)
  // 每个 AV 当前选中的 magnetId；缺失 = 未选
  const [selected, setSelected] = useState<Record<number, number>>({})
  // 跨 AV 批量复制成功的反馈
  const [bulkCopiedAt, setBulkCopiedAt] = useState(0)
  // 「追加115」成功反馈
  const [bulkAppendedAt, setBulkAppendedAt] = useState(0)
  const [sharedHasText, setSharedHasText] = useState(false)
  // 「去115」：页面加载后读取 Redis 中的 115 索引（后端后台定时扫描，不实时查 115）；
  // 开关只做过滤、即时生效，不再每次切换都联网重查
  const [hideIn115, setHideIn115] = useState(true)
  const [in115Codes, setIn115Codes] = useState<Set<string>>(new Set())
  const [d115Checking, setD115Checking] = useState(false)
  const [page, setPage] = useState(1)
  const PAGE_SIZE = 60
  const topRef = useRef<HTMLDivElement>(null)

  async function refreshSharedHasText() {
    try {
      const r = await get<{ ok?: boolean; text?: string }>('/api/shared/clipboard')
      setSharedHasText(!!r?.text?.trim())
    } catch {
      // 共享输入框接口不可用时不显示清理按钮
    }
  }

  // 只在标签激活时读取一次共享输入框是否有内容；追加/清除后本页立即更新
  useEffect(() => {
    if (active) void refreshSharedHasText()
  }, [active, taskIdsKey])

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
  const pageCount = Math.max(1, Math.ceil(shown.length / PAGE_SIZE))
  const currentPage = Math.min(page, pageCount)
  const pageShown = shown.slice((currentPage - 1) * PAGE_SIZE, currentPage * PAGE_SIZE)
  useEffect(() => { setPage(1) }, [filter, hideVr, hideIn115, videos, taskId])
  const prevDetailPageRef = useRef(currentPage)
  useEffect(() => {
    if (prevDetailPageRef.current !== currentPage) {
      prevDetailPageRef.current = currentPage
      scrollPageToTop()
      topRef.current?.scrollIntoView({ behavior: 'auto', block: 'start' })
    }
  }, [currentPage])
  useEffect(() => {
    topRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' })
  }, [currentPage])


  useEffect(() => {
    let alive = true
    setLoading(true)
    setError('')
    Promise.allSettled(normalizedTaskIds.map((id) =>
      get<VideoWithMagnets[]>(`/api/tasks/${id}/videos`)))
      .then((results) => {
        if (!alive) return
        const lists: VideoWithMagnets[][] = []
        const errors: string[] = []
        results.forEach((r, idx) => {
          if (r.status === 'fulfilled') lists.push(r.value ?? [])
          else errors.push(`任务 #${normalizedTaskIds[idx]}：${(r.reason as Error)?.message || '加载失败'}`)
        })
        setVideos(mergeTaskVideoLists(lists))
        if (lists.length === 0 && errors.length > 0) setError(errors.join('；'))
        else if (errors.length > 0) setError(`${errors.join('；')}（其余任务已正常合并）`)
      })
      .finally(() => {
        if (alive) setLoading(false)
      })
    return () => {
      alive = false
    }
  }, [taskIdsKey])

  async function removeTask() {
    if (!taskId || isMerged) return
    if (!(await confirmDialog(`确认删除任务 #${taskId}？`))) return
    setDeleting(true)
    setError('')
    try {
      await post(`/api/tasks/${taskId}/delete`)
      if (onDeleted) onDeleted()
      else navigate('/crawler/tasks')
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setDeleting(false)
    }
  }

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

  function selectAllFirstMagnets() {
    const next: Record<number, number> = { ...selected }
    for (const v of shown) {
      if (v.magnets[0]) next[v.videoId] = v.magnets[0].id
    }
    setSelected(next)
  }

  function clearSelection() {
    setSelected({})
  }

  // 遍历所有 selected（不限于当前筛选后的 shown），保证选中的磁力一条不漏
  function collectSelectedUrls(): string[] {
    const urls: string[] = []
    for (const [videoIdStr, magnetId] of Object.entries(selected)) {
      const v = videos.find((x) => x.videoId === Number(videoIdStr))
      if (!v) continue
      const m = v.magnets.find((x) => x.id === magnetId)
      if (m?.magnetUrl) urls.push(m.magnetUrl)
    }
    return urls
  }

  async function onCopySelected() {
    const urls = collectSelectedUrls()
    if (urls.length === 0) return
    // 每个磁力链接之间空一行
    await copyText(urls.join('\n\n'))
    setBulkCopiedAt(Date.now())
    window.setTimeout(() => setBulkCopiedAt(0), 1500)
  }

  // 把当前选中的磁力（与「复制选中」相同内容）追加到 115 网盘页的共享输入框：追加不替换，与原内容之间空一行
  async function onAppend115() {
    const urls = collectSelectedUrls()
    if (urls.length === 0) return
    try {
      const r = await post<{ ok: boolean; msg?: string }>('/api/shared/clipboard/append', {
        text: urls.join('\n\n'),
        updatedBy: isMerged ? `tasks:${taskIdsKey}` : `task:${taskId}`,
      })
      if (!r?.ok) throw new Error(r?.msg || '追加失败')
      setSharedHasText(true)
      setBulkAppendedAt(Date.now())
      window.setTimeout(() => setBulkAppendedAt(0), 1500)
      showGlobalToast(`已追加 ${urls.length} 条磁力到 115 共享输入框`)
    } catch (e) {
      showGlobalToast(`追加 115 失败：${(e as Error).message}`, false)
    }
  }

  async function onClear115() {
    if (!sharedHasText) return
    const first = await confirmDialog('确认清除 115 共享输入框中的全部内容？', {
      title: '清除 115 共享输入框',
      confirmText: '继续',
      cancelText: '取消',
      danger: true,
    })
    if (!first) return
    const second = await confirmDialog('再次确认：清除后服务端与其它已连接页面中的共享文本都会立即变为空，且无法撤销。', {
      title: '二次确认清除',
      confirmText: '确认清除',
      cancelText: '取消',
      danger: true,
    })
    if (!second) return
    try {
      const r = await put<{ ok?: boolean; msg?: string }>('/api/shared/clipboard', {
        text: '',
        updatedBy: isMerged ? `tasks:${taskIdsKey}` : `task:${taskId}`,
      })
      if (!r?.ok) throw new Error(r?.msg || '清除失败')
      setSharedHasText(false)
      showGlobalToast('已清除 115 共享输入框')
    } catch (e) {
      showGlobalToast(`清除 115 失败：${(e as Error).message}`, false)
    }
  }

  const selectedCount = Object.keys(selected).length

  useHotkeys({
    PageUp: () => { if (currentPage > 1) setPage(currentPage - 1) },
    PageDown: () => { if (currentPage < pageCount) setPage(currentPage + 1) },
  }, active)

  return (
    <div className="p-6" ref={topRef}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          {!embedded && (
            <Button variant="ghost" size="sm" onClick={() => navigate('/crawler/tasks')}>
              <ArrowLeft size={15} /> 返回
            </Button>
          )}
          <h1 className="text-xl font-semibold">
            {isMerged ? `同站合并视图 · ${normalizedTaskIds.length} 个任务` : `任务 #${taskId}`}
          </h1>
          {isMerged && (
            <div className="flex flex-wrap items-center gap-1">
              {normalizedTaskIds.map((id) => (
                <span key={id} className="rounded-full bg-[var(--bg-hover)] px-2 py-0.5 text-[11px] text-[var(--text-muted)]">
                  #{id}
                </span>
              ))}
            </div>
          )}
        </div>
        {!isMerged && (
          <Button variant="ghost" size="sm" onClick={removeTask} disabled={deleting} title="删除任务">
            <Trash2 size={15} className="text-[var(--danger)]" /> {deleting ? '删除中…' : '删除任务'}
          </Button>
        )}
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

        {/* 去VR / 去115 是独立复选项，可同时勾选并取交集 */}
        <div className="h-4 w-px bg-[var(--border)]" />
        <label
          className={cn(
            'flex cursor-pointer select-none items-center gap-1.5 text-xs transition-colors',
            hideVr ? 'text-[var(--accent)]' : 'text-[var(--text-muted)]',
          )}
          title="隐藏番号里带 VR 的 AV"
        >
          <input
            type="checkbox"
            checked={hideVr}
            onChange={(e) => setHideVr(e.target.checked)}
            className="h-3.5 w-3.5 cursor-pointer accent-[var(--accent)]"
          />
          去VR
        </label>

        {/* 隐藏已在 115 中的 AV；可与去VR / filter 同时生效。结果在页面加载后后台预查 */}
        <label
          className={cn(
            'flex cursor-pointer select-none items-center gap-1.5 text-xs transition-colors',
            hideIn115 ? 'text-[var(--accent)]' : 'text-[var(--text-muted)]',
          )}
          title="隐藏已在 115 网盘中存在的 AV（自动后台核验，切开关即时生效）"
        >
          <input
            type="checkbox"
            checked={hideIn115}
            onChange={(e) => setHideIn115(e.target.checked)}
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

      <div className="mt-3 flex flex-wrap items-center gap-2 text-xs">
        <Button variant="outline" size="sm" onClick={selectAllFirstMagnets} disabled={shown.length === 0}>
          全选磁力（{shown.filter((v) => v.magnets[0]).length}）
        </Button>
        <Button variant="ghost" size="sm" onClick={clearSelection} disabled={selectedCount === 0}>
          清空选择
        </Button>
        <span className="text-[var(--text-muted)]">已选 {selectedCount} 个磁力（用于复制）· 点卡片/磁力行可切换选择</span>
      </div>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {loading && (
        <div className="mt-6 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {/* 悬浮按钮组：有选中磁力时显示复制/追加；115 共享文本非空时始终提供清除按钮 */}
      {(selectedCount > 0 || sharedHasText) && (
        <div className="fixed inset-x-3 bottom-[calc(0.75rem+env(safe-area-inset-bottom))] z-40 flex flex-wrap items-center justify-end gap-2 sm:inset-x-auto sm:bottom-auto sm:right-6 sm:top-20">
          {selectedCount > 0 && (
            <>
              <button
                type="button"
                onClick={onCopySelected}
                className="flex items-center gap-1.5 rounded-full bg-[var(--accent)] px-4 py-2 text-sm font-medium text-white shadow-lg transition-opacity hover:opacity-90"
                title="复制所有选中磁力到剪贴板"
              >
                {bulkCopiedAt > 0 ? <Check size={14} /> : <Copy size={14} />}
                {bulkCopiedAt > 0 ? `已复制 ${selectedCount}` : `复制选中（${selectedCount}）`}
              </button>
              <button
                type="button"
                onClick={onAppend115}
                className="flex items-center gap-1.5 rounded-full border border-[var(--accent)]/60 bg-[var(--bg-card)] px-4 py-2 text-sm font-medium text-[var(--accent)] shadow-lg transition-opacity hover:bg-[var(--accent-soft)]"
                title="把选中的磁力链接追加到 115 网盘页的共享输入框（保留原内容，追加时多空一行）"
              >
                {bulkAppendedAt > 0 ? <Check size={14} /> : <Plus size={14} />}
                {bulkAppendedAt > 0 ? `已追加 ${selectedCount}` : '追加115'}
              </button>
            </>
          )}
          {sharedHasText && (
            <button
              type="button"
              onClick={() => void onClear115()}
              className="flex items-center gap-1.5 rounded-full border border-[var(--danger)]/60 bg-[var(--bg-card)] px-4 py-2 text-sm font-medium text-[var(--danger)] shadow-lg transition-colors hover:bg-[var(--danger)]/10"
              title="清除 115 共享输入框中的全部文本（需要两次确认）"
            >
              <Trash2 size={14} /> 清除115
            </button>
          )}
        </div>
      )}
      {!loading && (
        <>
          <p className="mt-4 text-xs text-[var(--text-muted)]">
            共 {shown.length} 个番号
            {hideIn115 && in115Codes.size > 0 ? `（已隐藏在 115：${in115Codes.size} 个）` : ''}
          </p>
          <div className="mt-3 grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-4 xl:grid-cols-6">
            {pageShown.map((v) => {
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
                        data-cover="1"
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
          {shown.length > PAGE_SIZE && (
            <div className="mt-4 flex items-center justify-center gap-2">
              <Button variant="outline" size="sm" disabled={currentPage <= 1} onClick={() => setPage(currentPage - 1)}>上一页</Button>
              <span className="px-2 text-xs text-[var(--text-muted)]">{currentPage} / {pageCount}（共 {shown.length} 个）</span>
              <Button variant="outline" size="sm" disabled={currentPage >= pageCount} onClick={() => setPage(currentPage + 1)}>下一页</Button>
            </div>
          )}
        </>
      )}
    </div>
  )
}
