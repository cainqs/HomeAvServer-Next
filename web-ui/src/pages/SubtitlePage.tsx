import { useEffect, useState } from 'react'
import { Clapperboard, FolderOpen, AlertTriangle } from 'lucide-react'
import { get, post } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Spinner } from '../components/ui/spinner'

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
  video?: string
  msg?: string
}
interface OperationItem {
  opId: string
  type?: string
  status?: string
  currentInfo?: string
  files?: { name?: string; path?: string }
}

/**
 * 字幕生成：选一部 AV → 本机 m4 本地链路生成带中文字幕的 -C.mkv。
 * 后端 POST /api/subtitle/generate → opId；进度轮询 /api/operation/{opId}。
 * 链路：WhisperJAV（CrispASR parakeet GGUF / Apple GPU）转写 ja → Ollama qwen(无审查)译中 →
 *      ffmpeg 封装 -C.mkv（脚本/术语表/风格库在 HomeAvServer 仓库 scripts/avsub，内容不出本机）。
 * 默认引擎 whisperjav，可在请求里传 engine=mw 回退到 MacWhisper 分块转写。
 */
export function SubtitlePage() {
  const [dir, setDir] = useState('')
  const [files, setFiles] = useState<VideoItem[] | null>(null)
  const [selPath, setSelPath] = useState('')
  const [loadingVideos, setLoadingVideos] = useState(false)
  const [starting, setStarting] = useState(false)
  const [opId, setOpId] = useState<string | null>(null)
  const [running, setRunning] = useState(false)
  const [processingFile, setProcessingFile] = useState('')
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')

  // 挂载时找回正在运行的字幕任务（刷新/重开页面不丢进度，也不再允许再起第二个）
  useEffect(() => {
    let cancelled = false
    ;(async () => {
      try {
        const ops = await get<OperationItem[]>('/api/operations')
        const runningOp = ops?.find((o) => o.type === 'subtitle' && o.status === 'running')
        if (!cancelled && runningOp?.opId) {
          setOpId(runningOp.opId)
          setRunning(true)
          setProcessingFile(runningOp.files?.name ?? '')
          setNotice('已有字幕生成任务在运行中（同时只允许 1 个）')
        }
      } catch {
        /* 忽略：取不到不影响主流程 */
      }
    })()
    return () => {
      cancelled = true
    }
  }, [])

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
    setStarting(true)
    setError('')
    setNotice('')
    try {
      const res = await post<GenResp>('/api/subtitle/generate', { path: selPath })
      if (res.ok && res.opId) {
        setOpId(res.opId)
        setRunning(true)
        setProcessingFile(res.video ?? selPath.split('/').pop() ?? '该视频')
        setNotice(`已开始为 ${res.video ?? '该视频'} 生成本地中文字幕`)
      } else {
        setError(res.msg || '启动失败')
      }
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setStarting(false)
    }
  }

  async function onStop() {
    try {
      await post('/api/subtitle/stop', {})
      setNotice('已请求停止')
    } catch (e) {
      setError((e as Error).message)
    }
  }

  function fmtSize(n: number) {
    return `${(n / 1024 / 1024).toFixed(0)} MB`
  }

  return (
    <div className="p-6">
      <h1 className="flex items-center gap-2 text-xl font-semibold">
        <Clapperboard size={18} className="text-[var(--accent)]" />
        字幕生成
      </h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        选一部 AV → 本机链路生成<b>中文字幕</b>并封装为 <code>-C.mkv</code>：WhisperJAV（CrispASR GGUF / Apple GPU）转写日语
        → 本地 Qwen（无审查）译中 → ffmpeg 封装。内容不出本机，需 m4 本机 + WhisperJAV + Ollama。
      </p>

      <Card className="mt-6">
        <CardContent className="space-y-4 pt-5">
          <div>
            <label className="mb-1.5 block text-sm text-[var(--text-muted)]">① 定位存放视频的目录</label>
            <FolderPicker value={dir} onChange={onDirChange} placeholder="输入或浏览目录（如 ~/mnt/G/...）" />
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
              <div className="max-h-72 overflow-y-auto rounded-lg border border-[var(--border)]">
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
            <Button onClick={onStart} disabled={starting || !selPath || running}>
              {starting ? '启动中…' : running ? '有任务在运行中…' : '开始生成字幕'}
            </Button>
            <Button variant="outline" onClick={onStop} disabled={!running}>
              停止
            </Button>
            <span className="flex items-center gap-1.5 text-xs text-[var(--text-muted)]">
              <AlertTriangle size={13} className="text-[var(--warn)]" />
              同时只允许 1 个字幕任务。引擎：WhisperJAV（GGUF/Apple GPU）；全程需数分钟～数十分钟（长片要久些）。
            </span>
          </div>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {notice && <p className="mt-3 text-sm text-[var(--success)]">{notice}</p>}

      {opId && (
        <div className="mt-4">
          {processingFile && (
            <div className="mb-2 text-sm">
              正在处理的文件：<span className="font-semibold text-[var(--text)]">{processingFile}</span>
            </div>
          )}
          <OperationProgress
            opId={opId}
            onFinished={(status) => {
              setRunning(false)
              setSelPath('')
              setProcessingFile('')
              setNotice(status === 'done' ? '字幕生成已完成' : '字幕生成失败（见上方日志）')
            }}
          />
        </div>
      )}
    </div>
  )
}