import { useEffect, useState } from 'react'
import { ChevronDown, ChevronRight } from 'lucide-react'
import { post } from '../api/client'
import { useOperation } from '../api/useOperation'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { autoRenameDashSuffix } from '../lib/dupRename'
import type { DupGroup } from './DuplicatePage'

export function GlobalDuplicatePage() {
  const [groups, setGroups] = useState<DupGroup[]>([])
  const [totalGroups, setTotalGroups] = useState(0)
  const [totalFiles, setTotalFiles] = useState(0)
  const [scanning, setScanning] = useState(false)
  const [error, setError] = useState('')
  const [scanOpId, setScanOpId] = useState<string | null>(null)
  const [cleanOpId, setCleanOpId] = useState<string | null>(null)
  const [running, setRunning] = useState(false)
  const [expanded, setExpanded] = useState<Set<string>>(new Set())

  // 监听扫描 op 进度；完成后把 result 写入 groups
  const scanQuery = useOperation(scanOpId)
  const scanData = scanQuery.data
  const scanStatus = scanData?.status

  useEffect(() => {
    if (scanStatus !== 'done' || !scanData?.result) return
    if (!scanning) return
    const r = scanData.result as { totalGroups?: number; totalFiles?: number; groups?: DupGroup[] }
    setGroups(r.groups ?? [])
    setTotalGroups(r.totalGroups ?? 0)
    setTotalFiles(r.totalFiles ?? 0)
    setExpanded(new Set((r.groups ?? []).slice(0, 3).map((g) => g.code)))
    setScanning(false)
  }, [scanStatus, scanData, scanning])

  useEffect(() => {
    if (scanStatus !== 'error' || !scanning) return
    setError(scanData?.error ?? '扫描失败')
    setScanning(false)
  }, [scanStatus, scanData, scanning])

  async function onScan() {
    setScanning(true)
    setError('')
    setGroups([])
    setTotalGroups(0)
    setTotalFiles(0)
    setExpanded(new Set())
    setScanOpId(null)
    try {
      const res = await post<{ opId: string }>('/api/duplicate/global-scan', {})
      setScanOpId(res.opId)
    } catch (e) {
      setError((e as Error).message)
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
    setCleanOpId(null)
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

  const checkedCount = groups.reduce(
    (acc, g) => acc + g.files.filter((f) => f.isDelete).length,
    0,
  )

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">全局去重</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">跨盘扫描保留/重命名/完结目录，查找重复文件</p>

      <Card className="mt-6">
        <CardContent className="flex gap-3 pt-5">
          <Button onClick={onScan} disabled={scanning}>
            {scanning ? '扫描中...' : '开始全局扫描'}
          </Button>
          <Button variant="danger" onClick={onClean} disabled={running || groups.length === 0}>
            {running ? '清理中...' : `清理（${checkedCount}）`}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}

      {scanOpId && (
        <div className="mt-4">
          <OperationProgress
            opId={scanOpId}
            onFinished={(s) => {
              if (s === 'error') setError('扫描失败')
            }}
          />
        </div>
      )}

      {cleanOpId && (
        <div className="mt-4">
          <OperationProgress opId={cleanOpId} />
        </div>
      )}

      {scanning && !scanOpId && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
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
            <button
              type="button"
              className="flex w-full items-center gap-2 px-5 py-3 text-left text-sm hover:bg-[var(--bg-hover)]"
              onClick={() => toggleGroup(g.code)}
            >
              {expanded.has(g.code) ? <ChevronDown size={15} /> : <ChevronRight size={15} />}
              <span className="font-semibold text-[var(--accent)]">{g.code}</span>
              <span className="text-[var(--text-muted)]">{g.files.length} 个文件</span>
            </button>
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
    </div>
  )
}
