import { useCallback, useEffect, useRef, useState } from 'react'
import { RefreshCw, ScrollText, Square, Trash2, X } from 'lucide-react'
import { addTaskTab, mergeTaskIntoTab } from '../../lib/taskTabs'
import { get, post } from '../../api/client'
import { Button } from '../../components/ui/button'
import { Card } from '../../components/ui/card'
import { Spinner } from '../../components/ui/spinner'
import { Pill } from '../../components/ui/pill'
import { confirmDialog } from '../../lib/confirm'
import { useHotkeys } from '../../lib/useHotkeys'
import { scrollPageToTop } from '../../lib/scrollTop'

interface TaskListItem {
  id: number
  name: string
  source: string
  startedAt: string
  endedAt: string | null
  status: string
  videoCount: number
  magnetCount: number
}

const PAGE_SIZE = 20

function statusPill(status: string) {
  if (status === 'running') return <Pill tone="accent">运行中</Pill>
  if (status === 'completed') return <Pill tone="green">已完成</Pill>
  if (status === 'failed') return <Pill tone="red">失败</Pill>
  if (status === 'stopped') return <Pill tone="neutral">已停止</Pill>
  return <Pill>{status}</Pill>
}

function fmtTime(s: string | null): string {
  if (!s) return '—'
  const d = new Date(s)
  return Number.isNaN(d.getTime()) ? s : d.toLocaleString()
}

export function TasksPage() {
  const [tasks, setTasks] = useState<TaskListItem[]>([])
  const [page, setPage] = useState(1)
  const [totalCount, setTotalCount] = useState(0)
  const [totalPages, setTotalPages] = useState(1)
  const [loading, setLoading] = useState(false)
  const [deleting, setDeleting] = useState<number | null>(null)
  const [stopping, setStopping] = useState<number | null>(null)
  const [selected, setSelected] = useState<Set<number>>(new Set())
  const [batchDeleting, setBatchDeleting] = useState(false)
  const [error, setError] = useState('')

  // 日志弹窗：logTask 为当前查看的任务（null=关闭）；运行中任务 3s 轮询刷新
  const [logTask, setLogTask] = useState<TaskListItem | null>(null)
  const [logs, setLogs] = useState<string[]>([])
  const [logsLoading, setLogsLoading] = useState(false)
  const [logsError, setLogsError] = useState('')
  const logsTimer = useRef<ReturnType<typeof setInterval> | null>(null)

  const load = useCallback(async (p: number) => {
    setLoading(true)
    setError('')
    try {
      const res = await get<{ page: number; totalCount: number; totalPages: number; tasks: TaskListItem[] }>(
        `/api/tasks/list?page=${p}&pageSize=${PAGE_SIZE}`,
      )
      setTasks(res.tasks ?? [])
      setTotalCount(res.totalCount ?? 0)
      setTotalPages(res.totalPages ?? 1)
      setPage(res.page ?? p)
      setSelected(new Set())
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    load(1)
  }, [load])

  async function removeTask(id: number) {
    if (!await confirmDialog(`确认删除任务 #${id}？`)) return
    setDeleting(id)
    try {
      await post(`/api/tasks/${id}/delete`)
      await load(page)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setDeleting(null)
    }
  }

  async function stopTask(id: number) {
    if (!await confirmDialog(`停止任务 #${id}？已抓取的部分会保留在 DB。`)) return
    setStopping(id)
    try {
      await post(`/api/tasks/${id}/stop`, {})
      // 后台会在下一个取消检查点（页/视频边界）抛 OperationCanceledException
      // 并把 status 写为 'stopped'。给 2s 宽限再刷新，让状态先入库。
      setTimeout(() => load(page), 2000)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setStopping(null)
    }
  }

  const loadLogs = useCallback(async (taskId: number) => {
    setLogsLoading(true)
    setLogsError('')
    try {
      const res = await get<{ taskId: number; logs: string[] }>(`/api/tasks/${taskId}/logs`)
      setLogs(res.logs ?? [])
    } catch (e) {
      setLogsError((e as Error).message)
    } finally {
      setLogsLoading(false)
    }
  }, [])

  function openLogs(task: TaskListItem) {
    setLogs([])
    setLogTask(task)
    loadLogs(task.id)
    // 运行中任务：3s 轮询刷新日志；结束任务一次性读取
    if (task.status === 'running') {
      logsTimer.current = setInterval(() => loadLogs(task.id), 3000)
    }
  }

  function closeLogs() {
    if (logsTimer.current) {
      clearInterval(logsTimer.current)
      logsTimer.current = null
    }
    setLogTask(null)
  }

  // 组件卸载时清理轮询
  useEffect(() => () => {
    if (logsTimer.current) clearInterval(logsTimer.current)
  }, [])

  const allSelected = tasks.length > 0 && tasks.every((t) => selected.has(t.id))

  function toggleSelect(id: number) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })
  }

  function toggleSelectAll() {
    setSelected((prev) => {
      if (allSelected) return new Set()
      return new Set(tasks.map((t) => t.id))
    })
  }

  async function removeSelected() {
    if (selected.size === 0) return
    if (!await confirmDialog(`确认删除选中的 ${selected.size} 个任务？`)) return
    setBatchDeleting(true)
    try {
      await post('/api/tasks/batch-delete', { ids: [...selected] })
      await load(page)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setBatchDeleting(false)
    }
  }

  const prevTasksPageRef = useRef(page)
  useEffect(() => {
    if (prevTasksPageRef.current !== page) {
      prevTasksPageRef.current = page
      scrollPageToTop()
    }
  }, [page])

  useHotkeys({
    PageUp: () => { if (!logTask && !loading && page > 1) void load(page - 1) },
    PageDown: () => { if (!logTask && !loading && page < totalPages) void load(page + 1) },
  })

  return (
    <div className="p-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-semibold">爬取任务</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">共 {totalCount} 个任务</p>
        </div>
        <div className="flex flex-wrap gap-2">
          {selected.size > 0 && (
            <Button variant="secondary" onClick={removeSelected} disabled={batchDeleting}>
              <Trash2 size={15} className="text-[var(--danger)]" />
              {batchDeleting ? '删除中...' : `删除选中 (${selected.size})`}
            </Button>
          )}
          <Button variant="outline" onClick={() => load(page)} disabled={loading}>
            <RefreshCw size={15} className={loading ? 'animate-spin' : ''} /> 刷新
          </Button>
        </div>
      </div>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {loading && (
        <div className="mt-6 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {!loading && (
        <>
          <label className="mt-4 flex cursor-pointer items-center gap-2 text-sm text-[var(--text-muted)]">
            <input
              type="checkbox"
              className="h-4 w-4 accent-[var(--accent)]"
              checked={allSelected}
              onChange={toggleSelectAll}
            />
            全选当前页
          </label>

          <div className="mt-2 space-y-2">
            {tasks.map((t) => (
              <a
                key={t.id}
                href={`/crawler/tasks-window?add=${t.id}&source=${encodeURIComponent(t.source || '')}&name=${encodeURIComponent(t.name || '')}`}
                className="block"
                title="点击在顶部打开任务详情；Shift+点击按网站合并到已打开的详情标签"
                onClick={(e) => {
                  if (e.metaKey || e.ctrlKey || e.altKey || e.button !== 0) return
                  e.preventDefault()
                  if (e.shiftKey) {
                    // 同一网站只保留一个详情标签；把当前任务并入该网站的 taskIds
                    mergeTaskIntoTab({ id: t.id, source: t.source || undefined, name: t.name || undefined })
                    return
                  }
                  // 只在顶部标题栏新增/激活标签，不跳转：列表页保持显示，点击顶部标签再查看详情
                  addTaskTab({ id: t.id, source: t.source || undefined, name: t.name || undefined })
                }}
              >
              <Card
                className="flex cursor-pointer flex-wrap items-center gap-x-3 gap-y-2 px-3 py-3 transition-colors hover:border-[var(--accent)] sm:flex-nowrap sm:px-4"
              >
                <input
                  type="checkbox"
                  className="h-4 w-4 shrink-0 accent-[var(--accent)]"
                  checked={selected.has(t.id)}
                  onClick={(e) => e.stopPropagation()}
                  onChange={() => toggleSelect(t.id)}
                />
                <div className="min-w-0 flex-1 basis-[calc(100%-2rem)] sm:basis-auto">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="min-w-0 truncate font-medium">{t.name}</span>
                    {statusPill(t.status)}
                    <Pill>{t.source}</Pill>
                  </div>
                  <p className="mt-1 text-xs text-[var(--text-muted)]">
                    开始 {fmtTime(t.startedAt)} · 结束 {fmtTime(t.endedAt)}
                  </p>
                </div>
                <div className="ml-auto flex shrink-0 items-center gap-1 sm:ml-0 sm:gap-3">
                <div className="mr-2 flex items-center gap-3 text-xs text-[var(--text-muted)] sm:mr-0 sm:gap-4">
                  <span>{t.videoCount} 视频</span>
                  <span>{t.magnetCount} 磁力</span>
                </div>
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={(e) => {
                    e.stopPropagation()
                    openLogs(t)
                  }}
                  title="查看日志"
                >
                  <ScrollText size={15} />
                </Button>
                {t.status === 'running' && (
                  <Button
                    variant="ghost"
                    size="sm"
                    disabled={stopping === t.id}
                    onClick={(e) => {
                      e.stopPropagation()
                      stopTask(t.id)
                    }}
                    title="停止任务"
                  >
                    <Square size={14} className="fill-[var(--danger)] text-[var(--danger)]" />
                  </Button>
                )}
                <Button
                  variant="ghost"
                  size="sm"
                  disabled={deleting === t.id}
                  onClick={(e) => {
                    e.stopPropagation()
                    removeTask(t.id)
                  }}
                >
                  <Trash2 size={15} className="text-[var(--danger)]" />
                </Button>
                </div>
              </Card>
              </a>
            ))}
            {tasks.length === 0 && <p className="py-16 text-center text-sm text-[var(--text-muted)]">暂无任务</p>}
          </div>
        </>
      )}

      {totalPages > 1 && (
        <div className="mt-5 flex items-center justify-center gap-2">
          <Button variant="outline" size="sm" disabled={page <= 1} onClick={() => load(page - 1)}>
            上一页
          </Button>
          <span className="px-2 text-xs text-[var(--text-muted)]">
            {page} / {totalPages}
          </span>
          <Button variant="outline" size="sm" disabled={page >= totalPages} onClick={() => load(page + 1)}>
            下一页
          </Button>
        </div>
      )}

      {/* 任务日志弹窗：点 X 或点遮罩（弹窗外部分）关闭 */}
      {logTask && (
        <div
          className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-3 sm:p-6"
          onClick={closeLogs}
        >
          <div
            className="flex max-h-[calc(100dvh-1.5rem)] w-full max-w-2xl flex-col overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-card)] sm:max-h-full"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="flex items-center justify-between gap-2 border-b border-[var(--border)] px-4 py-2">
              <div className="min-w-0">
                <p className="truncate text-sm font-semibold text-[var(--accent)]">
                  任务日志 #{logTask.id}
                  <span className="ml-2 font-normal text-[var(--text-muted)]">{logTask.name}</span>
                </p>
                <p className="text-xs text-[var(--text-muted)]">
                  开始 {fmtTime(logTask.startedAt)}
                  {logTask.status === 'running' && ' · 运行中（每 3s 自动刷新）'}
                </p>
              </div>
              <button
                type="button"
                className="shrink-0 text-[var(--text-muted)] hover:text-[var(--text)]"
                onClick={closeLogs}
                title="关闭"
              >
                <X size={18} />
              </button>
            </div>
            <div className="max-h-[65dvh] overflow-y-auto bg-black/30 p-3 sm:max-h-[70vh] sm:p-4">
              {logsLoading && logs.length === 0 && (
                <p className="text-xs text-[var(--text-muted)]">加载中…</p>
              )}
              {!logsLoading && logs.length === 0 && (
                <p className="text-xs text-[var(--text-muted)]">暂无日志</p>
              )}
              {logsError && <p className="text-xs text-[var(--danger)]">{logsError}</p>}
              {logs.length > 0 && (
                <pre className="whitespace-pre-wrap break-all font-mono text-xs leading-relaxed text-[var(--text)]">
                  {logs.join('\n')}
                </pre>
              )}
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
