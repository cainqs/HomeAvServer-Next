import { useState } from 'react'
import { post } from '../api/client'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { autoRenameDashSuffix } from '../lib/dupRename'
import { ChevronDown, ChevronRight, Images, X } from 'lucide-react'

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
  const [path, setPath] = useState('')
  const [groups, setGroups] = useState<DupGroup[]>([])
  const [totalGroups, setTotalGroups] = useState(0)
  const [totalFiles, setTotalFiles] = useState(0)
  const [scanning, setScanning] = useState(false)
  const [error, setError] = useState('')
  const [opId, setOpId] = useState<string | null>(null)
  const [running, setRunning] = useState(false)
  const [generating, setGenerating] = useState(false)
  const [genMsg, setGenMsg] = useState('')
  const [expanded, setExpanded] = useState<Set<string>>(new Set())
  const [thumbs, setThumbs] = useState<{ code: string; items: ThumbItem[] } | null>(null)
  const [thumbsLoading, setThumbsLoading] = useState(false)

  async function onScan() {
    if (!path) return
    setScanning(true)
    setError('')
    setOpId(null)
    try {
      const res = await post<{ totalGroups: number; totalFiles: number; groups: DupGroup[] }>(
        '/api/duplicate/scan',
        { path },
      )
      setGroups(res.groups ?? [])
      setTotalGroups(res.totalGroups ?? 0)
      setTotalFiles(res.totalFiles ?? 0)
      setExpanded(new Set((res.groups ?? []).slice(0, 3).map((g) => g.code)))
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setScanning(false)
    }
  }

  function toggleFile(code: string, fullName: string) {
    setGroups((prev) =>
      prev.map((g) => {
        if (g.code !== code) return g
        // 1) 先切换勾选
        const toggled = g.files.map((f) =>
          f.fullName === fullName ? { ...f, isDelete: !f.isDelete } : f,
        )
        // 2) 清掉该组里所有现存的 changeName / newFullName，
        //    然后按当前勾选状态重新跑一遍自动重命名（WinForms AutoRenameDashSuffix 语义）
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
    setOpId(null)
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
      setOpId(res.opId)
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
      <h1 className="text-xl font-semibold">去重</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">查找并清理重复的 AV 文件（保留最佳，其余标记删除）</p>

      <Card className="mt-6">
        <CardContent className="flex gap-3 pt-5">
          <FolderPicker value={path} onChange={setPath} />
          <Button onClick={onScan} disabled={scanning || !path}>
            {scanning ? '扫描中...' : '扫描'}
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
      {genMsg && <p className="mt-3 text-sm text-[var(--text)]">{genMsg}</p>}
      {scanning && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {opId && (
        <div className="mt-4">
          <OperationProgress opId={opId} />
        </div>
      )}

      {groups.length > 0 && (
        <p className="mt-4 text-sm text-[var(--text-muted)]">
          {totalGroups} 组 / {totalFiles} 个文件，已勾选删除 {checkedCount} 个
        </p>
      )}

      <div className="mt-4 space-y-3">
        {groups.map((g) => (
          <Card key={g.code}>
            <div className="flex w-full items-center gap-2 px-5 py-2.5">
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
                    className={`flex cursor-pointer items-center gap-3 px-5 py-2 text-sm hover:bg-[var(--bg-hover)] ${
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
                      className={`flex min-w-0 flex-1 items-baseline gap-1.5 truncate ${
                        f.isDelete ? 'line-through' : ''
                      }`}
                      title={f.changeName && f.newFullName ? `将重命名为 ${f.newFullName}` : f.fullName}
                    >
                      <span className="truncate">{f.name}</span>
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
                    {f.isChinese && (
                      <span className="shrink-0 rounded bg-[var(--bg-hover)] px-1.5 py-0.5 text-[10px] text-[var(--warn)]">
                        中字
                      </span>
                    )}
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
          className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-6"
          onClick={() => setThumbs(null)}
        >
          <div
            className="flex max-h-full w-full max-w-5xl flex-col overflow-hidden rounded-xl border border-[var(--border)] bg-[var(--bg-card)]"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="flex items-center justify-between border-b border-[var(--border)] px-4 py-2">
              <span className="text-sm font-semibold text-[var(--accent)]">{thumbs.code}</span>
              <button
                type="button"
                className="text-[var(--text-muted)] hover:text-[var(--text)]"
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
    </div>
  )
}
