import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, ArrowDown, ArrowUp, Clapperboard, FolderOpen, Play, RefreshCw, Square, Subtitles, X } from 'lucide-react'
import { get, post } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Spinner } from '../components/ui/spinner'
import { playSingleLocal } from '../components/player/playPlaylist'
import { localPlayFailMessage } from '../components/player/playLocal'
import { detectOs, serverPathToWindowsPath } from '../components/player/playLocal'

interface VideoItem {
  name: string
  path: string
  size: number
}
interface VideoListResp {
  dir: string
  files: VideoItem[]
}
interface GenResp {
  ok: boolean
  opId?: string
  taskId?: string
  video?: string
  queued?: boolean
  position?: number
  msg?: string
  error?: string
}
interface QueueTask {
  id: string
  name: string
  fileName?: string
  path: string
  opId?: string
  createdAt?: number
  position?: number
}
interface HistoryTask {
  id: string
  name: string
  fileName?: string
  path: string
  engine?: string
  status: 'done' | 'error' | 'stopped' | string
  error?: string
  errorDetail?: string
  createdAt?: number
  startedAt?: number
  finishedAt?: number
}
interface QueueCounts {
  running: number
  queued: number
  done: number
  error: number
  stopped: number
  total: number
}
interface QueueResp {
  running: QueueTask | null
  queued: QueueTask[]
  history?: HistoryTask[]
  counts?: QueueCounts
}

/**
 * 字幕生成：提交任务进入队列，同时只执行 1 个；可查看正在执行与排队列表，并调整排队顺序/移除排队任务。
 * 链路：WhisperJAV（CrispASR parakeet GGUF / Apple GPU）转写 ja → Ollama qwen 译中 → ffmpeg 封装 -C.mkv。
 */
export function SubtitlePage() {
  const [dir, setDir] = useState('')
  const [files, setFiles] = useState<VideoItem[] | null>(null)
  const [selPath, setSelPath] = useState('')
  const [loadingVideos, setLoadingVideos] = useState(false)
  const [starting, setStarting] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')

  const [queue, setQueue] = useState<QueueResp>({ running: null, queued: [], history: [], counts: { running: 0, queued: 0, done: 0, error: 0, stopped: 0, total: 0 } })
  const [queueLoading, setQueueLoading] = useState(false)
  const [reordering, setReordering] = useState(false)
  const [busyId, setBusyId] = useState<string | null>(null)
  const [retryingAll, setRetryingAll] = useState(false)
  const startingRef = useRef(false)
  const lastStartClickRef = useRef(0)

  const loadQueue = useCallback(async (silent = true) => {
    if (!silent) setQueueLoading(true)
    try {
      const q = await get<QueueResp>('/api/subtitle/queue')
      setQueue({
        running: q?.running ?? null,
        queued: q?.queued ?? [],
        history: q?.history ?? [],
        counts: q?.counts ?? { running: q?.running ? 1 : 0, queued: q?.queued?.length ?? 0, done: 0, error: 0, stopped: 0, total: 0 },
      })
    } catch {
      /* 忽略轮询失败 */
    } finally {
      if (!silent) setQueueLoading(false)
    }
  }, [])

  useEffect(() => {
    void loadQueue()
    const t = window.setInterval(() => { void loadQueue() }, 2000)
    return () => window.clearInterval(t)
  }, [loadQueue])

  async function onDirChange(v: string) {
    setDir(v)
    setSelPath('')
    setFiles(null)
    if (!v.trim()) return
    setLoadingVideos(true)
    setError('')
    try {
      const res = await get<VideoListResp>(`/api/subtitle/videos?dir=${encodeURIComponent(v)}`)
      setFiles(res.files ?? [])
    } catch (e) {
      setError((e as Error).message)
      setFiles([])
    } finally {
      setLoadingVideos(false)
    }
  }

  async function onStart() {
    if (!selPath) {
      setError('请先在目录里选择一部视频文件')
      return
    }
    // 防抖 + 请求进行中锁：快速双击/连点只提交一次
    const now = Date.now()
    if (startingRef.current || now - lastStartClickRef.current < 500) return
    lastStartClickRef.current = now
    const selName = (selPath.split(/[\\/]/).pop() || '').toLowerCase()
    const busyNames = new Set<string>()
    if (queue.running?.path) busyNames.add((queue.running.path.split(/[\\/]/).pop() || '').toLowerCase())
    for (const q of queue.queued) if (q.path) busyNames.add((q.path.split(/[\\/]/).pop() || '').toLowerCase())
    if (selName && busyNames.has(selName)) {
      setError('')
      setNotice('该文件已在字幕任务中（正在执行或排队），请勿重复添加')
      return
    }
    startingRef.current = true
    setStarting(true)
    setError('')
    setNotice('')
    try {
      const res = await post<GenResp>('/api/subtitle/generate', { path: selPath })
      if (res.ok) {
        const name = res.video ?? selPath.split(/[\\/]/).pop() ?? '该视频'
        setNotice(res.queued
          ? `已加入字幕队列（第 ${res.position} 位）：${name}`
          : `已开始生成字幕：${name}`)
        setSelPath('')
        await loadQueue()
      } else {
        setError(res.error || res.msg || '启动失败')
      }
    } catch (e) {
      setError((e as Error).message)
    } finally {
      startingRef.current = false
      setStarting(false)
    }
  }

  async function onStopRunning() {
    try {
      await post('/api/subtitle/stop', {})
      setNotice('已请求停止当前字幕任务；队列中的下一个会自动继续')
      await loadQueue()
    } catch (e) {
      setError((e as Error).message)
    }
  }

  async function onMoveQueued(index: number, delta: number) {
    const target = index + delta
    if (target < 0 || target >= queue.queued.length) return
    const ids = queue.queued.map((x) => x.id)
    const tmp = ids[index]
    ids[index] = ids[target]
    ids[target] = tmp
    setReordering(true)
    setError('')
    // 先本地更新，避免轮询覆盖造成闪动
    const nextQueued = queue.queued.slice()
    const [item] = nextQueued.splice(index, 1)
    nextQueued.splice(target, 0, item)
    setQueue((q) => ({ ...q, queued: nextQueued.map((x, i) => ({ ...x, position: i + 1 })) }))
    try {
      const res = await post<{ ok: boolean; msg?: string }>('/api/subtitle/queue/reorder', { ids })
      if (!res.ok) throw new Error(res.msg || '调整顺序失败')
      await loadQueue()
    } catch (e) {
      setError((e as Error).message)
      await loadQueue()
    } finally {
      setReordering(false)
    }
  }

  async function onPlayCompleted(h: HistoryTask) {
    if (!h.path) return
    const outPath = h.path.replace(/\.[^./\\]+$/, '') + '-C.mkv'
    const target = detectOs() === 'win' ? serverPathToWindowsPath(outPath) : outPath
    const ok = await playSingleLocal(target)
    if (!ok) setNotice(localPlayFailMessage())
  }

  async function onRetryHistory(h: HistoryTask) {
    setError('')
    setNotice('')
    try {
      const res = await post<GenResp>('/api/subtitle/generate', { path: h.path, historyId: h.id })
      if (!res.ok) throw new Error(res.error || res.msg || '重新加入失败')
      const name = res.video || h.name
      setNotice(res.queued
        ? `已重新加入字幕队列（第 ${res.position} 位）：${name}`
        : `已重新开始生成字幕：${name}`)
      await loadQueue()
    } catch (e) {
      setError((e as Error).message)
    }
  }

  async function onRetryAllFailed() {
    const busyPaths = new Set<string>()
    if (queue.running?.path) busyPaths.add(queue.running.path)
    for (const q of queue.queued) busyPaths.add(q.path)
    const targets = (queue.history ?? []).filter((h) => h.status === 'error' && h.path && !busyPaths.has(h.path))
    if (targets.length === 0) {
      setNotice('没有可重试的失败任务')
      return
    }
    setRetryingAll(true)
    setError('')
    setNotice('')
    let okCount = 0
    let failCount = 0
    try {
      for (const h of targets) {
        try {
          const res = await post<GenResp>('/api/subtitle/generate', { path: h.path, historyId: h.id })
          if (res.ok) okCount++
          else failCount++
        } catch {
          failCount++
        }
      }
      setNotice(`已重新加入 ${okCount} 个失败任务${failCount > 0 ? `，${failCount} 个失败` : ''}`)
      await loadQueue()
    } finally {
      setRetryingAll(false)
    }
  }

  async function onRemoveQueued(id: string) {
    setBusyId(id)
    setError('')
    try {
      await post('/api/subtitle/queue/remove', { id })
      await loadQueue()
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setBusyId(null)
    }
  }

  function fmtSize(n: number) {
    return `${(n / 1024 / 1024).toFixed(0)} MB`
  }

  return (
    <div className="p-6">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold">
            <Clapperboard size={18} className="text-[var(--accent)]" />
            字幕生成
          </h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            提交后进入队列，同时只执行 1 个字幕任务；支持调整排队顺序或移除排队任务。内容不出本机，需本机 + WhisperJAV + Ollama。
          </p>
        </div>
        <Button variant="outline" size="sm" onClick={() => void loadQueue(false)} disabled={queueLoading}>
          <RefreshCw size={14} className={queueLoading ? 'animate-spin' : ''} /> 刷新队列
        </Button>
      </div>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {notice && <p className="mt-3 text-sm text-[var(--success)]">{notice}</p>}

      {/* 队列统计 */}
      <div className="mt-4 flex flex-wrap items-center gap-2 text-xs">
        <span className="rounded-full bg-[var(--accent-soft)] px-2.5 py-1 font-medium text-[var(--accent)]">正在执行 {(queue.counts?.running ?? 0)}</span>
        <span className="rounded-full bg-[var(--bg-hover)] px-2.5 py-1 text-[var(--text)]">排队中 {(queue.counts?.queued ?? queue.queued.length)}</span>
        <span className="rounded-full bg-emerald-500/15 px-2.5 py-1 text-emerald-400">已完成 {(queue.counts?.done ?? 0)}</span>
        {(queue.counts?.error ?? 0) > 0 && (
          <span className="rounded-full bg-red-500/15 px-2.5 py-1 text-red-400">失败 {(queue.counts?.error ?? 0)}</span>
        )}
        {(queue.counts?.stopped ?? 0) > 0 && (
          <span className="rounded-full bg-[var(--bg-hover)] px-2.5 py-1 text-[var(--text-muted)]">已停止 {(queue.counts?.stopped ?? 0)}</span>
        )}
        <span className="ml-1 text-[var(--text-muted)]">累计完成 {queue.counts?.total ?? 0} 个</span>
      </div>

      {/* 正在执行 */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>正在执行</CardTitle>
        </CardHeader>
        <CardContent>
          {queue.running ? (
            <div className="space-y-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="min-w-0">
                  <div className="flex items-center gap-2">
                    <span className="shrink-0 whitespace-nowrap rounded bg-[var(--accent-soft)] px-1.5 py-0.5 text-[11px] font-semibold text-[var(--accent)]">运行中</span>
                    <span className="truncate text-sm font-medium" title={queue.running.path}>{queue.running.name}</span>
                  </div>
                  <p className="mt-1 break-all text-xs text-[var(--text-muted)]">{queue.running.path}</p>
                </div>
                <Button variant="outline" size="sm" onClick={() => void onStopRunning()}>
                  <Square size={13} /> 停止当前
                </Button>
              </div>
              {queue.running.opId && (
                <OperationProgress
                  key={queue.running.opId}
                  opId={queue.running.opId}
                  onFinished={() => { void loadQueue() }}
                />
              )}
            </div>
          ) : (
            <p className="text-sm text-[var(--text-muted)]">当前没有正在执行的字幕任务</p>
          )}
        </CardContent>
      </Card>

      {/* 排队中 */}
      <Card className="mt-4">
        <CardHeader className="flex flex-row items-center justify-between gap-2">
          <CardTitle>排队中（{queue.queued.length}）</CardTitle>
        </CardHeader>
        <CardContent>
          {queue.queued.length === 0 ? (
            <p className="text-sm text-[var(--text-muted)]">暂无排队任务</p>
          ) : (
            <div className="space-y-2">
              {queue.queued.map((t, i) => (
                <div key={t.id} className="flex items-center gap-2 rounded-lg border border-[var(--border)] bg-[var(--bg-card)] px-2 py-2 sm:px-3">
                  <span className="w-6 shrink-0 text-center text-xs font-semibold text-[var(--text-muted)]">{i + 1}</span>
                  <div className="min-w-0 flex-1">
                    <p className="truncate text-sm font-medium" title={t.path}>{t.name}</p>
                    <p className="truncate text-[11px] text-[var(--text-muted)]" title={t.path}>{t.path}</p>
                  </div>
                  <div className="flex shrink-0 items-center gap-1">
                    <Button
                      size="sm"
                      variant="ghost"
                      disabled={i === 0 || reordering}
                      onClick={() => void onMoveQueued(i, -1)}
                      title="上移"
                    >
                      <ArrowUp size={14} />
                    </Button>
                    <Button
                      size="sm"
                      variant="ghost"
                      disabled={i === queue.queued.length - 1 || reordering}
                      onClick={() => void onMoveQueued(i, 1)}
                      title="下移"
                    >
                      <ArrowDown size={14} />
                    </Button>
                    <Button
                      size="sm"
                      variant="ghost"
                      disabled={busyId === t.id}
                      onClick={() => void onRemoveQueued(t.id)}
                      title="移除排队任务"
                    >
                      <X size={14} />
                    </Button>
                  </div>
                </div>
              ))}
            </div>
          )}
        </CardContent>
      </Card>

      {/* 历史完成记录 */}
      <Card className="mt-4">
        <CardHeader className="flex flex-row items-center justify-between gap-2">
          <CardTitle>最近记录（{(queue.history ?? []).length}）</CardTitle>
          {(queue.history ?? []).some((h) => h.status === 'error') && (
            <Button size="sm" variant="outline" onClick={() => void onRetryAllFailed()} disabled={retryingAll}>
              {retryingAll ? '加入中…' : `重试全部失败（${(queue.history ?? []).filter((h) => h.status === 'error').length}）`}
            </Button>
          )}
        </CardHeader>
        <CardContent>
          {(queue.history ?? []).length === 0 ? (
            <p className="text-sm text-[var(--text-muted)]">暂无历史记录</p>
          ) : (
            <div className="max-h-80 space-y-1.5 overflow-y-auto">
              {(queue.history ?? []).map((h) => {
                const ok = h.status === 'done'
                const stopped = h.status === 'stopped'
                const statusText = ok ? '已完成' : stopped ? '已停止' : '失败'
                const finished = h.finishedAt ? new Date(h.finishedAt * 1000).toLocaleString() : ''
                return (
                  <div key={`${h.id}-${h.finishedAt}`} className="rounded-lg border border-[var(--border)] bg-[var(--bg-card)] px-3 py-2">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className={
                        ok
                          ? 'shrink-0 whitespace-nowrap rounded bg-emerald-500/15 px-1.5 py-0.5 text-[10px] font-semibold text-emerald-400'
                          : stopped
                            ? 'shrink-0 whitespace-nowrap rounded bg-[var(--bg-hover)] px-1.5 py-0.5 text-[10px] font-semibold text-[var(--text-muted)]'
                            : 'shrink-0 whitespace-nowrap rounded bg-red-500/15 px-1.5 py-0.5 text-[10px] font-semibold text-red-400'
                      }>
                        {statusText}
                      </span>
                      <span className="min-w-0 flex-1 truncate text-sm" title={h.path}>{h.name}</span>
                      <span className="shrink-0 text-[11px] text-[var(--text-muted)]">{finished}</span>
                      {ok && (
                        <Button
                          size="sm"
                          onClick={() => void onPlayCompleted(h)}
                          title="播放生成的 -C 字幕视频（手机端在浏览器内在线播放）"
                        >
                          <Play size={13} /> 播放
                        </Button>
                      )}
                      <Button
                        size="sm"
                        variant="outline"
                        onClick={() => void onRetryHistory(h)}
                        title="把该文件重新加入字幕队列"
                      >
                        重新加入队列
                      </Button>
                    </div>
                    {h.status === 'error' && (h.error || h.errorDetail) && (
                      <div className="mt-1 space-y-1">
                        {h.error && <p className="text-xs text-[var(--danger)]">{h.error}</p>}
                        {h.errorDetail && h.errorDetail !== h.error && (
                          <details className="text-[11px] text-[var(--text-muted)]">
                            <summary className="cursor-pointer select-none">技术细节</summary>
                            <pre className="mt-1 max-h-32 overflow-auto whitespace-pre-wrap break-all rounded bg-[var(--bg-hover)] p-2">{h.errorDetail}</pre>
                          </details>
                        )}
                      </div>
                    )}
                  </div>
                )
              })}
            </div>
          )}
        </CardContent>
      </Card>

      {/* 手动添加任务 */}
      <Card className="mt-4">
        <CardHeader>
          <CardTitle className="flex items-center gap-2"><Subtitles size={16} /> 添加字幕任务</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <div>
            <label className="mb-1.5 block text-sm text-[var(--text-muted)]">① 定位存放视频的目录</label>
            <FolderPicker value={dir} onChange={onDirChange} placeholder="点击选择或输入目录（如 ~/mnt/G/...）" />
          </div>

          {loadingVideos && (
            <div className="flex items-center gap-2 text-sm text-[var(--text-muted)]">
              <Spinner className="h-4 w-4" /> 载入视频列表…
            </div>
          )}
          {!loadingVideos && files && (
            <div>
              <label className="mb-1.5 block text-sm text-[var(--text-muted)]">
                ② 选择视频（共 {files.length} 个）
              </label>
              <div className="max-h-64 overflow-y-auto rounded-lg border border-[var(--border)]">
                {files.length === 0 && (
                  <div className="px-4 py-6 text-center text-sm text-[var(--text-muted)]">该目录没有视频文件</div>
                )}
                {files.map((f) => (
                  <button
                    key={f.path}
                    type="button"
                    onClick={() => setSelPath(f.path)}
                    className={`flex w-full items-center gap-2 px-3 py-2 text-left text-sm hover:bg-[var(--bg-hover)] ${
                      selPath === f.path ? 'bg-[var(--bg-hover)] text-[var(--accent)]' : ''
                    }`}
                  >
                    <FolderOpen size={14} className="shrink-0 text-[var(--warn)]" />
                    <span className="truncate" title={f.path}>{f.name}</span>
                    <span className="ml-auto shrink-0 text-xs text-[var(--text-muted)]">{fmtSize(f.size)}</span>
                  </button>
                ))}
              </div>
            </div>
          )}

          {selPath && !starting && (
            <div className="flex flex-wrap items-center gap-3 rounded-lg border border-[var(--border)] bg-[var(--bg)] px-4 py-3">
              <span className="text-sm">已选：</span>
              <span className="max-w-full truncate text-sm text-[var(--text)]" title={selPath}>{selPath}</span>
            </div>
          )}

          <div className="flex flex-wrap items-center gap-3">
            <Button onClick={onStart} disabled={starting || !selPath}>
              {starting ? '提交中…' : '加入字幕队列 / 开始生成'}
            </Button>
            <span className="flex items-center gap-1.5 text-xs text-[var(--text-muted)]">
              <AlertTriangle size={13} className="text-[var(--warn)]" />
              正在执行时会自动排队；WhisperJAV（GGUF/Apple GPU）全程需数分钟～数十分钟。
            </span>
          </div>
        </CardContent>
      </Card>
    </div>
  )
}
