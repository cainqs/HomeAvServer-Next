import { useCallback, useEffect, useRef, useState } from 'react'
import { ArchiveRestore, DatabaseBackup, Download, RefreshCw, ShieldAlert, Upload } from 'lucide-react'
import { get, post, upload } from '../api/client'
import { OperationProgress } from '../components/OperationProgress'
import { FolderPicker } from '../components/FolderPicker'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { confirmDialog } from '../lib/confirm'
import { getLocalServiceInfo } from '../lib/localService'

interface SetupStatus {
  dbConnected: boolean
  dbHost?: string
  dbPort?: number
  database?: string
  tableCount: number
  videoCount: number
  hasData: boolean
  backupDir: string
}

interface BackupRunResult {
  ok: boolean
  file?: string
  sizeBytes?: number
  tables?: number
  totalRows?: number
  elapsedMs?: number
  msg?: string
}

function fmtBytes(n: number): string {
  if (!n || n <= 0) return '—'
  if (n >= 1024 ** 3) return `${(n / 1024 ** 3).toFixed(2)} GB`
  if (n >= 1024 ** 2) return `${(n / 1024 ** 2).toFixed(1)} MB`
  if (n >= 1024) return `${Math.round(n / 1024)} KB`
  return `${n} B`
}

export function BackupPage() {
  const [status, setStatus] = useState<SetupStatus | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [backingUp, setBackingUp] = useState(false)
  const [showBackupDialog, setShowBackupDialog] = useState(false)
  const [backupDirInput, setBackupDirInput] = useState('')
  const [runResult, setRunResult] = useState<BackupRunResult | null>(null)
  const [runError, setRunError] = useState('')
  const [file, setFile] = useState<File | null>(null)
  const [uploading, setUploading] = useState(false)
  const [restoreOpId, setRestoreOpId] = useState<string | null>(null)
  const [restoreMsg, setRestoreMsg] = useState('')
  const [restoreError, setRestoreError] = useState('')
  const finishedOpRef = useRef<string | null>(null)
  const [configDownloading, setConfigDownloading] = useState(false)
  const [configRestoring, setConfigRestoring] = useState(false)
  const [configFile, setConfigFile] = useState<File | null>(null)
  const [configMsg, setConfigMsg] = useState('')
  const [configError, setConfigError] = useState('')
  const [configScope, setConfigScope] = useState<'server' | 'client'>('server')

  const load = useCallback(async () => {
    setLoading(true)
    setError('')
    try {
      setStatus(await get<SetupStatus>('/api/setup/status'))
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    load()
    getLocalServiceInfo().then((local) => {
      setConfigScope(local ? 'client' : 'server')
    }).catch(() => {
      setConfigScope('server')
    })
  }, [load])

  function openBackupDialog() {
    setBackupDirInput(status?.backupDir || '')
    setShowBackupDialog(true)
  }

  async function runBackup() {
    const dir = backupDirInput.trim()
    if (!dir) {
      setRunError('请先选择备份文件夹')
      return
    }
    setShowBackupDialog(false)
    setBackingUp(true)
    setRunError('')
    setRunResult(null)
    try {
      const res = await post<BackupRunResult>('/api/db-backup/run', { directory: dir })
      setRunResult(res)
      if (!res.ok) setRunError(res.msg || '备份失败')
      await load()
    } catch (e) {
      setRunError((e as Error).message)
    } finally {
      setBackingUp(false)
    }
  }

  async function restoreSelected() {
    if (!file) {
      setRestoreError('请先选择备份 zip 文件')
      return
    }
    if (status?.hasData && !await confirmDialog(`当前数据库已有数据，确认用「${file.name}」覆盖恢复？`)) return
    setRestoreError('')
    setRestoreMsg('')
    setRestoreOpId(null)
    setUploading(true)
    try {
      const fd = new FormData()
      fd.append('file', file)
      if (status?.hasData) fd.append('replace', 'true')
      const res = await upload<{ ok: boolean; opId?: string; error?: string }>('/api/setup/restore', fd)
      if (!res.ok || !res.opId) setRestoreError(res.error || '恢复任务创建失败')
      else {
        setRestoreOpId(res.opId)
        setRestoreMsg(`正在从 ${file.name} 恢复…`)
      }
    } catch (e) {
      setRestoreError((e as Error).message)
    } finally {
      setUploading(false)
    }
  }

  async function downloadConfigBackup() {
    setConfigDownloading(true)
    setConfigError('')
    setConfigMsg('')
    try {
      const token = (() => { try { return localStorage.getItem('avAuthToken') ?? '' } catch { return '' } })()
      const headers: Record<string, string> = {}
      if (token) headers['X-Auth-Token'] = token
      const local = await getLocalServiceInfo()
      const base = local?.url ? local.url.replace(/\/+$/, '') : ''
      if (local?.token) headers['X-Local-Token'] = local.token
      const res = await fetch(`${base}/api/config-backup/export`, { headers })
      if (!res.ok) {
        let msg = `HTTP ${res.status}`
        try { const j = await res.json(); if (j?.error || j?.msg) msg = j.error || j.msg } catch { /* ignore */ }
        throw new Error(msg)
      }
      const blob = await res.blob()
      const cd = res.headers.get('Content-Disposition') || ''
      const m = cd.match(/filename=([^;]+)/i)
      const name = m ? m[1].replace(/"/g, '').trim() : `homeav-config-${Date.now()}.zip`
      const url = URL.createObjectURL(blob)
      const a = document.createElement('a')
      a.href = url
      a.download = name
      document.body.appendChild(a)
      a.click()
      a.remove()
      setTimeout(() => URL.revokeObjectURL(url), 5000)
      setConfigMsg(`已下载配置备份：${name}`)
    } catch (e) {
      setConfigError((e as Error).message)
    } finally {
      setConfigDownloading(false)
    }
  }

  async function restoreConfig() {
    if (!configFile) {
      setConfigError('请先选择配置备份 zip 文件')
      return
    }
    const target = configScope === 'client' ? '当前客户端本机配置（client）' : '当前服务端配置（server）'
    if (!await confirmDialog(`确认用所选配置备份覆盖${target}？恢复后会立即重新加载配置，部分启动项需要重启${configScope === 'client' ? '客户端' : '服务'}。`)) return
    setConfigRestoring(true)
    setConfigError('')
    setConfigMsg('')
    try {
      const fd = new FormData()
      fd.append('file', configFile)
      const res = await upload<{ ok: boolean; scope?: string; restored?: string[]; msg?: string; error?: string }>('/api/config-backup/restore', fd)
      if (!res.ok) throw new Error(res.error || res.msg || '恢复失败')
      setConfigMsg(res.msg || `已恢复 ${res.restored?.length ?? 0} 个配置文件`)
      setConfigFile(null)
      await load()
    } catch (e) {
      setConfigError((e as Error).message)
    } finally {
      setConfigRestoring(false)
    }
  }

  return (
    <div className="mx-auto max-w-4xl p-6 pb-16">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold">
            <DatabaseBackup size={20} /> 备份与恢复
          </h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            备份导出全部 public 表到 zip（<code>backup.sql</code> + <code>manifest.json</code>），恢复时选择一个备份 zip 即可。
          </p>
        </div>
        <Button variant="outline" onClick={load} disabled={loading}>
          <RefreshCw size={15} className={loading ? 'animate-spin' : ''} /> 刷新
        </Button>
      </div>

      {error && <p className="mt-4 rounded-lg border border-[var(--danger)]/30 bg-[var(--danger)]/10 px-3 py-2 text-sm text-[var(--danger)]">{error}</p>}
      {loading && !status && <div className="mt-8 flex justify-center"><Spinner className="h-6 w-6" /></div>}

      {status && (
        <Card className="mt-6">
          <CardHeader><CardTitle>当前数据库</CardTitle></CardHeader>
          <CardContent className="grid grid-cols-1 gap-3 text-sm md:grid-cols-2">
            <div className="flex justify-between gap-3">
              <span className="text-[var(--text-muted)]">连接</span>
              <span className="font-mono">{status.dbConnected ? '已连接' : '未连接'} · {status.dbHost}:{status.dbPort}/{status.database}</span>
            </div>
            <div className="flex justify-between gap-3">
              <span className="text-[var(--text-muted)]">表 / 影片</span>
              <span>{status.tableCount} / {status.videoCount.toLocaleString()}</span>
            </div>
            <div className="flex justify-between gap-3 md:col-span-2">
              <span className="shrink-0 text-[var(--text-muted)]">备份目录</span>
              <span className="break-all font-mono text-xs">{status.backupDir}</span>
            </div>
          </CardContent>
        </Card>
      )}

      <Card className="mt-6">
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
          <CardTitle>立即备份</CardTitle>
          <Button onClick={openBackupDialog} disabled={backingUp || !status?.dbConnected}>
            <DatabaseBackup size={15} /> {backingUp ? '备份中…' : '立即备份'}
          </Button>
        </CardHeader>
        <CardContent className="space-y-2">
          {runResult?.ok && (
            <div className="rounded-lg border border-[var(--success)]/30 bg-[var(--success)]/10 px-3 py-2 text-xs text-[var(--text)]">
              <p className="font-medium text-[var(--success)]">备份完成</p>
              <p className="mt-1 break-all font-mono">{runResult.file}</p>
              <p className="mt-1 text-[var(--text-muted)]">
                大小 {fmtBytes(runResult.sizeBytes ?? 0)} · {runResult.tables ?? 0} 张表 / {runResult.totalRows?.toLocaleString() ?? 0} 行 · 耗时 {((runResult.elapsedMs ?? 0) / 1000).toFixed(1)}s
              </p>
            </div>
          )}
          {runError && <p className="text-sm text-[var(--danger)]">备份失败：{runError}</p>}
          {!runResult && !runError && <p className="text-xs text-[var(--text-muted)]">点击「立即备份」后会先选择备份文件夹；默认建议用上面的备份目录，保留最近 8 份。</p>}
        </CardContent>
      </Card>

      {showBackupDialog && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-3 sm:p-4" onClick={() => setShowBackupDialog(false)}>
          <div className="w-full max-w-xl" onClick={(e) => e.stopPropagation()}>
            <Card className="max-h-[calc(100dvh-1.5rem)] overflow-y-auto">
              <CardHeader><CardTitle>选择备份文件夹</CardTitle></CardHeader>
              <CardContent className="space-y-4">
                <p className="text-xs text-[var(--text-muted)]">点击输入框选择备份 zip 保存到哪个文件夹（本机服务端路径）。</p>
                <FolderPicker value={backupDirInput} onChange={setBackupDirInput} placeholder="点击选择备份文件夹（如 ~/OneDrive/Backups/HomeAvServer）" />
                <div className="flex justify-end gap-2">
                  <Button variant="outline" onClick={() => setShowBackupDialog(false)}>取消</Button>
                  <Button onClick={runBackup} disabled={!backupDirInput.trim() || backingUp}>
                    <DatabaseBackup size={15} /> 开始备份
                  </Button>
                </div>
              </CardContent>
            </Card>
          </div>
        </div>
      )}

      <Card className="mt-6">
        <CardHeader><CardTitle>从备份文件恢复</CardTitle></CardHeader>
        <CardContent className="space-y-4">
          <div className="flex flex-wrap items-center gap-3">
            <input
              type="file"
              accept=".zip,application/zip"
              onChange={(e) => {
                setFile(e.target.files?.[0] ?? null)
                setRestoreError('')
                setRestoreMsg('')
                setRestoreOpId(null)
              }}
              className="max-w-full text-sm text-[var(--text)]"
            />
            <Button onClick={restoreSelected} disabled={uploading || !file || !!restoreOpId}>
              <ArchiveRestore size={15} /> {uploading ? '上传中…' : '从所选文件恢复'}
            </Button>
          </div>
          <p className="text-xs text-[var(--text-muted)]">
            选择由 HomeAvServer 导出的 <code>*.zip</code>（含 backup.sql + manifest.json）。当前数据库已有数据时恢复会覆盖现有数据，执行前会再次确认。
          </p>
          {restoreError && <p className="text-sm text-[var(--danger)]"><ShieldAlert size={14} className="inline" /> {restoreError}</p>}
          {restoreMsg && <p className="text-xs text-[var(--text-muted)]">{restoreMsg}</p>}
          {restoreOpId && (
            <OperationProgress
              opId={restoreOpId}
              onFinished={(s) => {
                if (finishedOpRef.current === restoreOpId) return
                finishedOpRef.current = restoreOpId
                setRestoreOpId(null)
                if (s === 'done') {
                  setRestoreMsg('恢复完成，数据库已更新。')
                  setFile(null)
                  load()
                } else {
                  setRestoreError('恢复失败（详情见上方日志）')
                }
              }}
            />
          )}
        </CardContent>
      </Card>

      <Card className="mt-6">
        <CardHeader><CardTitle>配置备份与恢复</CardTitle></CardHeader>
        <CardContent className="space-y-4">
          <div className="flex flex-wrap items-center gap-2 text-xs">
            <span className="rounded-full border border-[var(--border)] bg-[var(--bg-hover)] px-2.5 py-1 font-medium">
              当前范围：{configScope === 'client' ? '客户端本机（client）' : '服务端（server）'}
            </span>
          </div>
          <p className="text-xs text-[var(--text-muted)]">
            {configScope === 'client'
              ? '导出客户端本机（client）配置目录中的全部顶层 JSON 配置（如 drives-config.json、conventional-folders.json、client-files.json、fetcher-config.json、api-config.json）及客户端 launcher.json/desktop.json；新增的顶层 JSON 会自动包含，不包含服务端配置。'
              : '导出服务端（server）配置目录中的全部顶层 JSON 配置（如 runtime-config.json（含 Bark、Jellyfin、抓取、小模型、输入同步、文件控制等）、appsettings.json、drives-config.json、conventional-folders.json、monitor-config.json、fetcher-config.json、api-config.json）及 launcher.json/desktop.json；新增的顶层 JSON 会自动包含，不包含客户端本机配置。'}
          </p>
          <p className="text-xs text-[var(--text-muted)]">
            备份包包含密码、密钥和 token，请妥善保管；不包含数据库数据（数据库请使用上方全库备份）。备份包带 server/client 范围标识，不能跨端恢复。
          </p>
          <div className="flex flex-wrap items-center gap-3">
            <Button variant="outline" onClick={downloadConfigBackup} disabled={configDownloading}>
              <Download size={15} /> {configDownloading ? '打包中…' : '下载配置备份'}
            </Button>
          </div>
          {configError && <p className="text-sm text-[var(--danger)]"><ShieldAlert size={14} className="inline" /> {configError}</p>}
          {configMsg && <p className="text-xs text-[var(--text-muted)]">{configMsg}</p>}
          <div className="border-t border-[var(--border)] pt-4 space-y-2">
            <p className="text-sm font-medium">从配置备份恢复</p>
            <div className="flex flex-wrap items-center gap-3">
              <input
                type="file"
                accept=".zip,application/zip"
                onChange={(e) => { setConfigFile(e.target.files?.[0] ?? null); setConfigError(''); setConfigMsg('') }}
                className="max-w-full text-sm text-[var(--text)]"
              />
              <Button variant="danger" onClick={restoreConfig} disabled={configRestoring || !configFile}>
                <Upload size={15} /> {configRestoring ? '恢复中…' : '恢复配置'}
              </Button>
            </div>
            <p className="text-xs text-[var(--text-muted)]">
              恢复只接受带相同 server/client 范围标识的备份，会覆盖当前端对应配置文件并立即重新加载；端口/监听地址/服务地址等启动项需要重启对应服务或客户端后生效。执行前会再次确认。
            </p>
          </div>
        </CardContent>
      </Card>
    </div>
  )
}
