import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { get, post } from '../api/client'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'

interface ScannedFile {
  name: string
  path: string
  size: number
  sizeFormatted: string
  dir: string
}

export function RemoveFolderPage() {
  const [path, setPath] = useState('')
  const [scanning, setScanning] = useState(false)
  const [scanError, setScanError] = useState('')
  const [scanOp, setScanOp] = useState<{ files: ScannedFile[]; total: number; sizeGB: number } | null>(null)
  const [execOpId, setExecOpId] = useState<string | null>(null)
  const [executing, setExecuting] = useState(false)

  const { data: settings } = useQuery({
    queryKey: ['settings'],
    queryFn: () => get<{ removeFolderSizeGB: number }>('/api/settings'),
  })

  async function onScan() {
    if (!path) return
    setScanning(true)
    setScanError('')
    setExecOpId(null)
    try {
      const res = await post<{ files: ScannedFile[]; total: number; sizeGB: number }>(
        '/api/remove-folder/scan',
        { path },
      )
      setScanOp({ files: res.files ?? [], total: res.total ?? 0, sizeGB: res.sizeGB })
    } catch (e) {
      setScanError((e as Error).message)
    } finally {
      setScanning(false)
    }
  }

  async function onExecute() {
    if (!path) return
    setExecuting(true)
    setScanError('')
    try {
      const res = await post<{ opId: string }>('/api/remove-folder/execute', { path })
      setExecOpId(res.opId)
    } catch (e) {
      setScanError((e as Error).message)
    } finally {
      setExecuting(false)
    }
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">清理文件夹</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        扫描并移动大于 {settings?.removeFolderSizeGB ?? 0.5} GB 的视频文件到清理目录
      </p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap gap-3 pt-5">
          <FolderPicker value={path} onChange={setPath} />
          <Button onClick={onScan} disabled={scanning || !path}>
            {scanning ? '扫描中...' : '扫描'}
          </Button>
          <Button
            variant="danger"
            onClick={onExecute}
            disabled={executing || !path || !scanOp || scanOp.total === 0}
          >
            {executing ? '移动中...' : '执行移动'}
          </Button>
        </CardContent>
      </Card>

      {scanError && <p className="mt-3 text-sm text-[var(--danger)]">{scanError}</p>}
      {scanning && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {scanOp && (
        <Card className="mt-4">
          <CardHeader>
            <CardTitle>扫描结果：{scanOp.total} 个文件</CardTitle>
          </CardHeader>
          <CardContent>
            <div className="scroll-x max-h-96 overflow-auto rounded-lg border border-[var(--border)]">
              <table className="w-full min-w-[560px] text-sm">
                <thead className="sticky top-0 bg-[var(--bg-hover)] text-left text-xs text-[var(--text-muted)]">
                  <tr>
                    <th className="px-3 py-2">文件</th>
                    <th className="px-3 py-2">目录</th>
                    <th className="px-3 py-2 text-right">大小</th>
                  </tr>
                </thead>
                <tbody>
                  {scanOp.files.map((f) => (
                    <tr key={f.path} className="border-t border-[var(--border)]">
                      <td className="max-w-0 truncate px-3 py-1.5">{f.name}</td>
                      <td className="max-w-0 truncate px-3 py-1.5 text-[var(--text-muted)]">{f.dir}</td>
                      <td className="px-3 py-1.5 text-right">{f.sizeFormatted}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </CardContent>
        </Card>
      )}

      {execOpId && (
        <div className="mt-4">
          <OperationProgress opId={execOpId} />
        </div>
      )}
    </div>
  )
}
