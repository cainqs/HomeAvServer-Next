import { useEffect, useState } from 'react'
import { post } from '../api/client'
import { FolderPicker } from '../components/FolderPicker'
import { Cover } from '../components/Cover'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { confirmDialog } from '../lib/confirm'
import { useHotkeys } from '../lib/useHotkeys'
import { scrollPageToTop } from '../lib/scrollTop'
import { isChineseSubtitleName } from '../lib/chineseSubtitle'
import { ChinesePill } from '../components/ChinesePill'

interface KeepFile {
  fullName: string
  name: string
  avId: string
  size: number
  sizeFormatted: string
}
interface KeepCard {
  fullName: string
  name: string
  title: string
  code: string
  cover: string
  sizeFormatted: string
}

const PAGE_SIZE = 20

export function ChooseKeepPage() {
  const [path, setPath] = useState('')
  const [files, setFiles] = useState<KeepFile[]>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [page, setPage] = useState(0)
  const [cards, setCards] = useState<KeepCard[]>([])
  const [loadingPage, setLoadingPage] = useState(false)
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [keepSelected, setKeepSelected] = useState(false)
  const [deleting, setDeleting] = useState(false)
  const [msg, setMsg] = useState('')

  async function onLoad() {
    if (!path) return
    setLoading(true)
    setError('')
    setMsg('')
    setSelected(new Set())
    setPage(0)
    try {
      const res = await post<{ total: number; files: KeepFile[] }>('/api/choosekeep/load', { path })
      setFiles(res.files ?? [])
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  const totalPages = Math.max(1, Math.ceil(files.length / PAGE_SIZE))
  const pageFiles = files.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE)

  useEffect(() => {
    setSelected(new Set())
  }, [page])

  useEffect(() => {
    let cancelled = false
    if (pageFiles.length === 0) {
      setCards([])
      return
    }
    setLoadingPage(true)
    post<{ cards: KeepCard[] }>('/api/choosekeep/page', { files: pageFiles })
      .then((res) => {
        if (!cancelled) setCards(res.cards ?? [])
      })
      .catch((e) => {
        if (!cancelled) setError((e as Error).message)
      })
      .finally(() => {
        if (!cancelled) setLoadingPage(false)
      })
    return () => {
      cancelled = true
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [page, files])

  function toggle(fullName: string) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(fullName)) next.delete(fullName)
      else next.add(fullName)
      return next
    })
  }

  // 删除模式：删除本页勾选的；保留模式：保留本页勾选的、删除其余（对齐非 Next 版「保留所选」语义）
  const pageCardNames = cards.map((c) => c.fullName)
  const toDeleteNames = keepSelected
    ? pageCardNames.filter((n) => !selected.has(n))
    : pageCardNames.filter((n) => selected.has(n))

  async function onDelete() {
    if (toDeleteNames.length === 0) return
    const confirmText = keepSelected
      ? `将保留选中的 ${pageCardNames.length - toDeleteNames.length} 个，删除本页其余 ${toDeleteNames.length} 个影片（不可恢复）。确认删除？`
      : `将删除选中的 ${toDeleteNames.length} 个影片（不可恢复）。确认删除？`
    if (!await confirmDialog(confirmText)) return
    setDeleting(true)
    setMsg('')
    try {
      const deletedSet = new Set(toDeleteNames)
      const res = await post<{ deletedCount: number; deletedSizeFormatted: string; failed: string[] }>(
        '/api/choosekeep/delete',
        { files: toDeleteNames },
      )
      setMsg(`已删除 ${res.deletedCount} 个文件（${res.deletedSizeFormatted}）${res.failed?.length ? `，失败 ${res.failed.length} 个` : ''}`)
      setFiles((prev) => {
        const next = prev.filter((f) => !deletedSet.has(f.fullName))
        setPage((p) => Math.min(p, Math.max(0, Math.ceil(next.length / PAGE_SIZE) - 1)))
        return next
      })
      setSelected(new Set())
    } catch (e) {
      setMsg(`删除失败：${(e as Error).message}`)
    } finally {
      setDeleting(false)
    }
  }

  function goPage(next: number) {
    setPage(next)
    scrollPageToTop()
  }

  useHotkeys({
    PageUp: () => { if (page > 0) goPage(page - 1) },
    PageDown: () => { if (page < totalPages - 1) goPage(page + 1) },
  })

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">选择保留</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">浏览文件夹，勾选卡片；默认删除所选，勾选「保留所选（删除其余）」时删除未选中的</p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap gap-3 pt-5">
          <FolderPicker value={path} onChange={setPath} />
          <Button onClick={onLoad} disabled={loading || !path}>
            {loading ? '加载中...' : '加载'}
          </Button>
          <label className="flex cursor-pointer select-none items-center gap-1.5 text-sm text-[var(--text-muted)]">
            <input
              type="checkbox"
              className="accent-[var(--accent)]"
              checked={keepSelected}
              onChange={(e) => setKeepSelected(e.target.checked)}
            />
            保留所选（删除其余）
          </label>
          <Button variant="danger" onClick={onDelete} disabled={deleting || toDeleteNames.length === 0}>
            {deleting ? '删除中...' : keepSelected ? `删除其余（${toDeleteNames.length}）` : `删除所选（${toDeleteNames.length}）`}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className="mt-3 text-sm text-[var(--text)]">{msg}</p>}

      {files.length > 0 && (
        <div className="mt-4 flex flex-wrap items-center justify-between gap-2">
          <span className="text-sm text-[var(--text-muted)]">共 {files.length} 个文件</span>
          <div className="flex items-center gap-2">
            <Button size="sm" variant="outline" onClick={() => goPage(Math.max(0, page - 1))} disabled={page === 0}>
              上一页
            </Button>
            <span className="text-sm text-[var(--text-muted)]">
              {page + 1} / {totalPages}
            </span>
            <Button
              size="sm"
              variant="outline"
              onClick={() => goPage(Math.min(totalPages - 1, page + 1))}
              disabled={page >= totalPages - 1}
            >
              下一页
            </Button>
          </div>
        </div>
      )}

      {loadingPage ? (
        <div className="mt-6 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      ) : (
        <div className="mt-4 grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-4">
          {cards.map((c) => (
            <label
              key={c.fullName}
              className={`cursor-pointer overflow-hidden rounded-xl border bg-[var(--bg-card)] transition-colors ${
                selected.has(c.fullName)
                  ? keepSelected
                    ? 'border-[var(--success)] ring-2 ring-[var(--success)]/30'
                    : 'border-[var(--danger)] ring-2 ring-[var(--danger)]/30'
                  : 'border-[var(--border)] hover:border-[var(--text-muted)]'
              }`}
            >
              <div className="relative">
                <Cover url={c.cover} localFile={c.fullName} promptText="需要补封面" className="aspect-video w-full" />
                <input
                  type="checkbox"
                  checked={selected.has(c.fullName)}
                  onChange={() => toggle(c.fullName)}
                  title={keepSelected ? '勾选=保留；未勾选=删除' : '勾选=删除'}
                  className={`absolute right-2 top-2 h-4 w-4 ${keepSelected ? 'accent-[var(--success)]' : 'accent-[var(--danger)]'}`}
                />
              </div>
              <div className="p-2">
                <div className="flex min-w-0 items-center gap-1.5">
                  <p className="truncate text-xs font-semibold text-[var(--accent)]">{c.code || c.name}</p>
                  {isChineseSubtitleName(c.fullName || c.name) && <ChinesePill />}
                </div>
                <p className="line-clamp-2 text-xs text-[var(--text-muted)]">{c.title}</p>
                <p className="mt-1 text-[10px] text-[var(--text-muted)]">{c.sizeFormatted}</p>
              </div>
            </label>
          ))}
        </div>
      )}

      {!loading && files.length === 0 && !error && (
        <p className="mt-8 text-center text-sm text-[var(--text-muted)]">选择一个文件夹开始浏览</p>
      )}
    </div>
  )
}
