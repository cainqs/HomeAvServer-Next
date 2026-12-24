import { useState } from 'react'
import { post } from '../api/client'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'

export function RenamePage() {
  const [path, setPath] = useState('')
  const [opId, setOpId] = useState<string | null>(null)
  const [running, setRunning] = useState(false)
  const [error, setError] = useState('')

  async function onExecute() {
    if (!path) return
    setRunning(true)
    setError('')
    setOpId(null)
    try {
      const res = await post<{ opId: string }>('/api/rename/execute', { path })
      setOpId(res.opId)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setRunning(false)
    }
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">批量重命名</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        扫描文件夹内的 AV 文件，按番号重命名并移动到重命名目录
      </p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap gap-3 pt-5">
          <FolderPicker value={path} onChange={setPath} />
          <Button onClick={onExecute} disabled={running || !path}>
            {running ? '提交中...' : '开始重命名'}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {opId && (
        <div className="mt-4">
          <OperationProgress opId={opId} />
        </div>
      )}
    </div>
  )
}
