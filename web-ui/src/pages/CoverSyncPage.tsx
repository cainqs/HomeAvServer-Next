import { useState } from 'react'
import { post } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { OperationProgress } from '../components/OperationProgress'

/**
 * 补封面：扫描所有驱动挂载根下 keep / fin 文件夹中「缺封面」的 AV 作为分母，
 * 按文件名番号查 DB 封面 URL，下载到视频所在目录并以同名 .jpg 落盘（播放器自动加载）。
 * 后端：POST /api/cover-sync/start → opId；进度轮询 /api/operation/{opId}。
 */
export function CoverSyncPage() {
  const [opId, setOpId] = useState<string | null>(null)
  const [starting, setStarting] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')

  async function onStart() {
    setStarting(true)
    setError('')
    setNotice('')
    try {
      const res = await post<{ ok: boolean; opId?: string; msg?: string }>('/api/cover-sync/start', {})
      if (res.ok && res.opId) {
        setOpId(res.opId)
        setNotice('已开始：先扫描 keep/fin 下缺封面的 AV，再按番号下载封面。')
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
      await post('/api/cover-sync/stop', {})
      setNotice('已请求停止')
    } catch (e) {
      setError((e as Error).message)
    }
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">补封面</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        扫描所有驱动挂载根下 keep / fin 文件夹（大小写不敏感）中<b>缺少封面</b>的 AV 作为分母，按文件名番号查数据库封面 URL，
        下载到视频所在目录并以<b>同名 .jpg</b> 落盘，播放器 / Infuse 自动加载为封面。每下载完一个进度条更新。
      </p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap items-center gap-3 pt-5">
          <Button onClick={onStart} disabled={starting}>
            {starting ? '启动中…' : '开始补封面'}
          </Button>
          <Button variant="outline" onClick={onStop}>
            停止
          </Button>
          <span className="text-xs text-[var(--text-muted)]">
            进度按「已处理 / 缺封面总数」推进；DB 无对应番号 URL 的记为跳过。
          </span>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {notice && <p className="mt-3 text-sm text-[var(--success)]">{notice}</p>}

      {opId && (
        <div className="mt-4">
          <OperationProgress opId={opId} />
        </div>
      )}
    </div>
  )
}