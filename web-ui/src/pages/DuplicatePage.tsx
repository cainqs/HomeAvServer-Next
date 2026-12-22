import { useEffect, useRef, useState } from 'react'
import { post } from '../api/client'
import { useOperation } from '../api/useOperation'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { autoRenameDashSuffix } from '../lib/dupRename'
import { isChineseSubtitleName } from '../lib/chineseSubtitle'
import { ChinesePill } from '../components/ChinesePill'
import { ChevronDown, ChevronRight, Images, X } from 'lucide-react'
import { SubtitleCleanupPanel } from './SubtitleCleanupPanel'

export interface DupFile {
  fullName: string
  name: string
  extension: string
  folder: string
  size: number
  sizeFormatted: string
  isChinese: boolean
  isDelete: boolean
  changeName: boolean
  newFullName: string | null
}
export interface DupGroup {
  code: string
  files: DupFile[]
}
interface ThumbItem {
  file: string
  name: string
  thumbs: string[]
}

export function DuplicatePage() {
  const [mode, setMode] = useState<'dup' | 'subtitle'>('dup')
  const [path, setPath] = useState('')
  const [isGlobal, setIsGlobal] = useState(false)
  const [groups, setGroups] = useState<DupGroup[]>([])
  const [totalGroups, setTotalGroups] = useState(0)
  const [totalFiles, setTotalFiles] = useState(0)
  const [scanning, setScanning] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const [scanOpId, setScanOpId] = useState<string | null>(null)
  const [cleanOpId, setCleanOpId] = useState<string | null>(null)
  const [running, setRunning] = useState(false)
  const [generating, setGenerating] = useState(false)
  const [genMsg, setGenMsg] = useState('')
  const [expanded, setExpanded] = useState<Set<string>>(new Set())
  const [thumbs, setThumbs] = useState<{ code: string; items: ThumbItem[] } | null>(null)
  const [thumbsLoading, setThumbsLoading] = useState(false)
  const finishedScanOpRef = useRef<string | null>(null)
  const finishedCleanOpRef = useRef<string | null>(null)

  const scanQuery = useOperation(scanOpId)
  const scanData = scanQuery.data
  const scanStatus = scanData?.status

  useEffect(() => {
    if (!scanOpId || !scanning) return
    if (scanStatus === 'done' && scanData?.result) {
      if (finishedScanOpRef.current === scanOpId) return
      finishedScanOpRef.current = scanOpId
      const r = scanData.result as { totalGroups?: number; totalFiles?: number; groups?: DupGroup[] }
      setGroups(r.groups ?? [])
      setTotalGroups(r.totalGroups ?? 0)
      setTotalFiles(r.totalFiles ?? 0)
      setExpanded(new Set((r.groups ?? []).slice(0, 3).map((g) => g.code)))
      setScanning(false)
    } else if (scanStatus === 'error') {
      if (finishedScanOpRef.current === scanOpId) return
      finishedScanOpRef.current = scanOpId
      setError(scanData?.error ?? '扫描失败')
      setScanning(false)
    }
  }, [scanStatus, scanData, scanOpId, scanning])

  async function onScan() {
    if (!isGlobal && !path) return
    setScanning(true)
    setError('')
    setGenMsg('')
    setGroups([])
    setTotalGroups(0)
    setTotalFiles(0)
    setExpanded(new Set())
    setScanOpId(null)
    finishedScanOpRef.current = null
    try {
      if (isGlobal) {
        const res = await post<{ opId: string }>('/api/duplicate/global-scan', {})
        setScanOpId(res.opId)
      } else {
        const res = await post<{ totalGroups: number; totalFiles: number; groups: DupGroup[] }>(
          '/api/duplicate/scan',
          { path },
        )
        setGroups(res.groups ?? [])
        setTotalGroups(res.totalGroups ?? 0)
        setTotalFiles(res.totalFiles ?? 0)
        setExpanded(new Set((res.groups ?? []).slice(0, 3).map((g) => g.code)))
        setScanning(false)
      }
    } catch (e) {
      setError((e as Error).message)
      setScanning(false)
    }
  }

  function toggleFile(code: string, fullName: string) {
    setGroups((prev) =>
      prev.map((g) => {
        if (g.code !== code) return g
        const toggled = g.files.map((f) =>
          f.fullName === fullName ? { ...f, isDelete: !f.isDelete } : f,
        )
        const cleared = toggled.map((f) =>
          f.changeName ? { ...f, changeName: false, newFullName: null } : f,
        )
        const renamed = autoRenameDashSuffix(cleared, g.code)
        return { ...g, files: renamed }
      }),
    )
  }

  function toggleGroup(code: string) {
    setExpanded((prev) => {
      const next = new Set(prev)
      if (next.has(code)) next.delete(code)
      else next.add(code)
      return next
    })
  }

  async function onClean() {
    setRunning(true)
    setError('')
    setNotice('')
    setCleanOpId(null)
    finishedCleanOpRef.current = null
    try {
      const res = await post<{ opId: string }>('/api/duplicate/clean', {
        groups: groups.map((g) => ({
          code: g.code,
          files: g.files.map((f) => ({
            fullName: f.fullName,
            isDelete: f.isDelete,
            changeName: f.changeName,
            newFullName: f.newFullName,
          })),
        })),
      })
      setCleanOpId(res.opId)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setRunning(false)
    }
  }

  async function onGenerate() {
    setGenerating(true)
    setGenMsg('')
    try {
      const res = await post<{ success?: boolean; error?: string }>('/api/duplicate/generate', {
        groups: groups.map((g) => ({ code: g.code, files: g.files.map((f) => f.fullName) })),
      })
      if (res.success) setGenMsg('✅ 已生成合并文件')
      else setGenMsg(`生成失败：${res.error ?? '未知错误'}`)
    } catch (e) {
      setGenMsg((e as Error).message)
    } finally {
      setGenerating(false)
    }
  }

  async function onThumbs(group: DupGroup) {
    setThumbsLoading(true)
    try {
      const res = await post<{ items: ThumbItem[] }>('/api/thumbnail', {
        files: group.files.map((f) => f.fullName),
      })
      setThumbs({ code: group.code, items: res.items ?? [] })
    } catch (e) {
      setGenMsg((e as Error).message)
    } finally {
      setThumbsLoading(false)
    }
  }

  const checkedCount = groups.reduce(
    (acc, g) => acc + g.files.filter((f) => f.isDelete).length,
    0,
  )

  return (
    <div className="p-6">
      <div className="mb-4 inline-flex rounded-[10px] border border-[var(--border)] bg-[color-mix(in_srgb,var(--bg)_55%,transparent)] p-1">
        <button
          type="button"
          onClick={() => setMode('dup')}
          className={`h-8 rounded-[7px] px-3 text-[13px] ${mode === 'dup' ? 'bg-[var(--bg-elevated)] font-medium text-[var(--text)] shadow-sm' : 'text-[var(--text-muted)] hover:text-[var(--text)]'}`}
        >
          重复文件去重
        </button>
        <button
          type="button"
          onClick={() => setMode('subtitle')}
          className={`h-8 rounded-[7px] px-3 text-[13px] ${mode === 'subtitle' ? 'bg-[var(--bg-elevated)] font-medium text-[var(--text)] shadow-sm' : 'text-[var(--text-muted)] hover:text-[var(--text)]'}`}
        >
          去无字幕 / 多余封面
        </button>
      </div>
      {mode === 'subtitle' ? <SubtitleCleanupPanel /> : (
      <>
      <h1 className="text-xl font-semibold">去重</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        查找并清理重复的 AV 文件（保留最佳，其余标记删除）。可选择单个文件夹，或勾选「全部」跨驱动器扫描。
      </p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap items-center gap-2 pt-5">
          <label className="flex cursor-pointer select-none items-center gap-1.5 text-sm text-[var(--text-muted)]">
            <input
              type="checkbox"
              className="accent-[var(--accent)]"
              checked={isGlobal}
              onChange={(e) => {
                setIsGlobal(e.target.checked)
                setGroups([])
                setTotalGroups(0)
                setTotalFiles(0)
                setExpanded(new Set())
                setError('')
                setNotice('')
              }}
            />
            全部（所有驱动器）
          </label>
          {!isGlobal && <FolderPicker value={path} onChange={setPath} />}
          <Button onClick={onScan} disabled={scanning || (!isGlobal && !path)}>
            {scanning ? '扫描中...' : isGlobal ? '开始全局扫描' : '扫描'}
          </Button>
          <Button variant="danger" onClick={onClean} disabled={running || groups.length === 0}>
            {running ? '清理中...' : `清理（${checkedCount}）`}
          </Button>
          <Button variant="outline" onClick={onGenerate} disabled={generating || groups.length === 0}>
            {generating ? '生成中...' : '生成合并文件'}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {notice && <p className="mt-3 text-sm text-[var(--text-muted)]">{notice}</p>}
      {genMsg && <p className="mt-3 text-sm text-[var(--text)]">{genMsg}</p>}
      {scanning && !scanOpId && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}
      {scanning && scanOpId && (
        <div className="mt-4">
          <OperationProgress opId={scanOpId} />
        </div>
      )}
      {cleanOpId && (
        <div className="mt-4">
          <OperationProgress
            opId={cleanOpId}
            onFinished={(s) => {
              if (finishedCleanOpRef.current === cleanOpId) return
              finishedCleanOpRef.current = cleanOpId
              setCleanOpId(null)
              if (s === 'done') {
                setNotice('清理完成，正在重新扫描最新结果…')
                void onScan()
              } else {
                setError('清理失败（详情见上方日志）')
              }
            }}
          />
        </div>
      )}

      {groups.length > 0 && (
        <p className="mt-4 text-sm text-[var(--text-muted)]">
          {totalGroups} 组 / {totalFiles} 个文件，已勾选删除 {checkedCount} 个
          {isGlobal ? ' · 全局扫描' : path ? ` · ${path}` : ''}
        </p>
      )}

      <div className="mt-4 space-y-3">
        {groups.map((g) => (
          <Card key={g.code}>
            <div className="flex w-full items-center gap-2 px-3 py-2.5 sm:px-5">
              <button
                type="button"
                className="flex flex-1 items-center gap-2 text-left text-sm hover:text-[var(--text)]"
                onClick={() => toggleGroup(g.code)}
              >
                {expanded.has(g.code) ? <ChevronDown size={15} /> : <ChevronRight size={15} />}
                <span className="font-semibold text-[var(--accent)]">{g.code}</span>
                <span className="text-[var(--text-muted)]">{g.files.length} 个文件</span>
              </button>
              <Button size="sm" variant="outline" onClick={() => onThumbs(g)} disabled={thumbsLoading}>
                <Images size={13} /> 缩略图
              </Button>
            </div>
            {expanded.has(g.code) && (
              <div className="border-t border-[var(--border)]">
                {g.files.map((f) => (
                  <label
                    key={f.fullName}
                    className={`flex cursor-pointer flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2.5 text-sm hover:bg-[var(--bg-hover)] sm:flex-nowrap sm:px-5 sm:py-2 ${
                      f.isDelete ? 'opacity-60' : ''
                    }`}
                  >
                    <input
                      type="checkbox"
                      checked={f.isDelete}
                      onChange={() => toggleFile(g.code, f.fullName)}
                      className="accent-[var(--accent)]"
                    />
                    <span
                      className={`flex min-w-0 flex-1 flex-wrap items-baseline gap-x-1.5 gap-y-0.5 ${
                        f.isDelete ? 'line-through' : ''
                      }`}
                      title={f.changeName && f.newFullName ? `将重命名为 ${f.newFullName}` : f.fullName}
                    >
                      <span className="min-w-0 max-w-full truncate">{f.name}</span>
                      {f.changeName && f.newFullName && (
                        <>
                          <span className="shrink-0 text-[var(--text-muted)]">→</span>
                          <span className="shrink-0 font-medium text-emerald-400">
                            {(f.newFullName.split(/[\\/]/).pop()) ?? f.newFullName}
                          </span>
                          <span className="shrink-0 rounded bg-emerald-500/15 px-1.5 py-0.5 text-[10px] font-medium text-emerald-400">
                            重命名
                          </span>
                        </>
                      )}
                    </span>
                    {(f.isChinese || isChineseSubtitleName(f.name)) && <ChinesePill />}
                    <span className="ml-auto shrink-0 text-xs text-[var(--text-muted)]">
                      {f.folder} · {f.sizeFormatted}
                    </span>
                  </label>
                ))}
              </div>
            )}
          </Card>
        ))}
      </div>

      {thumbs && (
        <div
          className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-3 sm:p-6"
          onClick={() => setThumbs(null)}
        >
          <div
            className="flex max-h-[calc(100dvh-1.5rem)] w-full max-w-5xl flex-col overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-card)] sm:max-h-full"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="flex items-center justify-between border-b border-[var(--border)] px-4 py-2">
              <span className="text-sm font-semibold text-[var(--accent)]">{thumbs.code}</span>
              <button
                type="button"
                className="inline-flex h-10 w-10 items-center justify-center rounded-lg text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)] md:h-auto md:w-auto md:rounded-none md:hover:bg-transparent"
                onClick={() => setThumbs(null)}
              >
                <X size={18} />
              </button>
            </div>
            <div className="space-y-4 overflow-y-auto p-4">
              {thumbs.items.map((item) => (
                <div key={item.file}>
                  <p className="mb-2 truncate text-xs text-[var(--text-muted)]" title={item.file}>
                    {item.name}
                  </p>
                  <div className="flex gap-2 overflow-x-auto">
                    {item.thumbs.map((t, i) => (
                      <img
                        key={t}
                        src={t}
                        data-cover="1"
                        alt={`${item.name} 帧 ${i + 1}`}
                        className="h-24 w-auto shrink-0 rounded border border-[var(--border)] object-cover"
                      />
                    ))}
                  </div>
                </div>
              ))}
              {thumbs.items.length === 0 && (
                <p className="text-center text-sm text-[var(--text-muted)]">无缩略图结果</p>
              )}
            </div>
          </div>
        </div>
      )}
      </>
      )}
    </div>
  )
}
