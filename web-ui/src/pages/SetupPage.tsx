import { useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { AlertTriangle, CheckCircle2, Database, FolderOpen, RefreshCw, Upload } from 'lucide-react'
import { get, upload } from '../api/client'
import { OperationProgress } from '../components/OperationProgress'

interface SetupStatus {
  dbConnected: boolean
  dbError?: string | null
  dbHost?: string
  dbPort?: number
  database?: string
  tableCount: number
  videoCount: number
  hasData: boolean
  configDir: string
  dataDir: string
  backupDir: string
  authRequired: boolean
}

export function SetupPage() {
  const qc = useQueryClient()
  const [file, setFile] = useState<File | null>(null)
  const [replace, setReplace] = useState(false)
  const [opId, setOpId] = useState<string | null>(null)
  const [uploading, setUploading] = useState(false)
  const [error, setError] = useState('')
  const [done, setDone] = useState(false)
  const finishedOpRef = useRef<string | null>(null)

  const { data, isLoading, isError, error: queryError, refetch } = useQuery({
    queryKey: ['setup-status'],
    queryFn: () => get<SetupStatus>('/api/setup/status'),
  })

  async function startRestore() {
    if (!file) {
      setError('请先选择备份 zip 文件')
      return
    }
    setError('')
    setDone(false)
    setUploading(true)
    try {
      const fd = new FormData()
      fd.append('file', file)
      if (replace) fd.append('replace', 'true')
      const res = await upload<{ ok: boolean; opId: string }>('/api/setup/restore', fd)
      setOpId(res.opId)
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e))
    } finally {
      setUploading(false)
    }
  }

  const status = data
  const needsSetup = status && !status.hasData

  return (
    <div className="mx-auto w-full max-w-4xl px-6 py-6">
      <div className="flex items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-semibold">初始化向导</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            检查数据库连接；数据库为空时可以从已有备份 zip 导入，或继续使用空库。
          </p>
        </div>
        <button
          type="button"
          onClick={() => refetch()}
          className="inline-flex h-9 items-center gap-1.5 rounded-xl border border-[var(--border)] px-3 text-sm text-[var(--text)] hover:bg-[var(--bg-hover)]"
        >
          <RefreshCw size={15} /> 刷新
        </button>
      </div>

      {isLoading && <p className="mt-6 text-sm text-[var(--text-muted)]">加载中...</p>}
      {isError && (
        <p className="mt-6 rounded-lg border border-[var(--danger)]/30 bg-[var(--danger)]/10 px-3 py-2 text-sm text-[var(--danger)]">
          获取初始化状态失败：{queryError instanceof Error ? queryError.message : String(queryError)}
        </p>
      )}

      {status && (
        <>
          <div className="mt-5 grid grid-cols-1 gap-3 sm:grid-cols-2">
            <div className="rounded-xl border border-[var(--border)] bg-[var(--bg-card)] p-4">
              <div className="flex items-center justify-between">
                <div className="flex items-center gap-2 text-sm font-semibold">
                  <Database size={16} /> 数据库
                </div>
                {status.dbConnected ? (
                  <span className="inline-flex items-center gap-1 text-xs text-[var(--success)]">
                    <CheckCircle2 size={14} /> 已连接
                  </span>
                ) : (
                  <span className="inline-flex items-center gap-1 text-xs text-[var(--danger)]">
                    <AlertTriangle size={14} /> 未连接
                  </span>
                )}
              </div>
              <div className="mt-3 space-y-1 text-sm">
                <div className="flex justify-between gap-3">
                  <span className="text-[var(--text-muted)]">地址</span>
                  <span className="font-mono">
                    {status.dbHost || '未配置'}:{status.dbPort}
                  </span>
                </div>
                <div className="flex justify-between gap-3">
                  <span className="text-[var(--text-muted)]">数据库</span>
                  <span>{status.database}</span>
                </div>
                <div className="flex justify-between gap-3">
                  <span className="text-[var(--text-muted)]">表数量 / 影片数</span>
                  <span>
                    {status.tableCount} / {status.videoCount.toLocaleString()}
                  </span>
                </div>
                {status.dbError && <p className="break-all pt-1 text-xs text-[var(--danger)]">{status.dbError}</p>}
              </div>
            </div>

            <div className="rounded-xl border border-[var(--border)] bg-[var(--bg-card)] p-4">
              <div className="flex items-center gap-2 text-sm font-semibold">
                <FolderOpen size={16} /> 运行信息
              </div>
              <div className="mt-3 space-y-1 text-sm">
                <div className="flex justify-between gap-3">
                  <span className="shrink-0 text-[var(--text-muted)]">配置目录</span>
                  <span className="break-all font-mono text-xs">{status.configDir}</span>
                </div>
                <div className="flex justify-between gap-3">
                  <span className="shrink-0 text-[var(--text-muted)]">默认备份目录</span>
                  <span className="break-all font-mono text-xs">{status.backupDir}</span>
                </div>
                <div className="flex justify-between gap-3">
                  <span className="text-[var(--text-muted)]">访问令牌认证</span>
                  <span>{status.authRequired ? '已开启' : '未开启（仅本机模式建议）'}</span>
                </div>
              </div>
            </div>
          </div>

          {needsSetup && (
            <div className="mt-4 rounded-xl border border-[var(--accent)]/40 bg-[var(--accent-soft)] px-4 py-3 text-sm">
              数据库目前没有影片数据。可以导入之前导出的备份 zip，也可以先跳过——之后在「配置中心 → 驱动器与文件夹」添加驱动器并运行爬虫或同步即可。
            </div>
          )}

          <div className="mt-5 rounded-xl border border-[var(--border)] bg-[var(--bg-card)] p-5">
            <h2 className="flex items-center gap-2 text-base font-semibold">
              <Upload size={17} /> 导入数据库备份
            </h2>
            <p className="mt-1 text-sm text-[var(--text-muted)]">
              选择由 HomeAvServer 导出的 <code>*.zip</code>（内含 <code>backup.sql</code> 与{' '}
              <code>manifest.json</code>）。
            </p>
            <div className="mt-4 flex flex-wrap items-center gap-3">
              <input
                type="file"
                accept=".zip,application/zip"
                onChange={(e) => setFile(e.target.files?.[0] ?? null)}
                className="text-sm text-[var(--text)]"
              />
              <label className="inline-flex items-center gap-1.5 text-sm text-[var(--text-muted)]">
                <input type="checkbox" checked={replace} onChange={(e) => setReplace(e.target.checked)} />
                覆盖已有数据（重置 public schema）
              </label>
              <button
                type="button"
                onClick={startRestore}
                disabled={uploading || !file}
                className="inline-flex h-9 items-center gap-1.5 rounded-xl bg-[var(--accent)] px-4 text-sm font-medium text-white disabled:cursor-not-allowed disabled:opacity-50"
              >
                <Upload size={15} /> {uploading ? '上传中…' : '开始导入'}
              </button>
            </div>
            {status.hasData && !replace && (
              <p className="mt-2 text-xs text-[var(--warn)]">
                当前数据库已有数据；导入前请勾选「覆盖已有数据」，否则后端会拒绝导入。
              </p>
            )}
            {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
            {opId && (
              <div className="mt-4">
                <OperationProgress
                  opId={opId}
                  onFinished={(s) => {
                    if (finishedOpRef.current === opId) return
                    finishedOpRef.current = opId
                    if (s === 'done') {
                      setDone(true)
                      setFile(null)
                    }
                    refetch()
                  }}
                />
              </div>
            )}
            {done && (
              <p className="mt-3 rounded-lg border border-[var(--success)]/30 bg-[var(--success)]/10 px-3 py-2 text-sm text-[var(--success)]">
                导入完成，数据库状态已刷新。
              </p>
            )}
          </div>
        </>
      )}
    </div>
  )
}
