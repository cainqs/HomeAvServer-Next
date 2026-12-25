import { useCallback, useEffect, useState } from 'react'
import { Database, RefreshCw, ShieldAlert, Trash2 } from 'lucide-react'
import { get, post } from '../api/client'
import { confirmDialog } from '../lib/confirm'
import { Button } from './ui/button'
import { Card, CardContent, CardHeader, CardTitle } from './ui/card'
import { Pill } from './ui/pill'

interface AvFileSyncMeta {
  ok: boolean
  count: number
  withCode: number
  added: number
  updated: number
  removed: number
  preserved: number
  unchanged: number
  unreadableMetadataCount: number
  unreadableMetadataSamples: string[]
  lastAttemptAt?: number
  lastSuccessAt?: number
  durationMs: number
  error?: string
}

interface AvFileSourceStatus {
  count: number
  meta?: AvFileSyncMeta
}

interface AvFileIndexStatus {
  redisConnected: boolean
  error?: string
  byCodeCount: number
  sources: Record<string, AvFileSourceStatus>
  scanning: Record<string, boolean>
}

const SOURCE_LABELS: Record<string, string> = { everything: '本地文件', '115': '115 网盘' }

function fmtTime(v?: number): string {
  if (!v) return '—'
  return new Date(v * 1000).toLocaleString()
}

/** AV 文件 Redis 索引：显示失败/保旧/待清理/元数据异常，并提供手动同步与显式清理。 */
export function AvFileIndexCard() {
  const [data, setData] = useState<AvFileIndexStatus | null>(null)
  const [busy, setBusy] = useState('')
  const [message, setMessage] = useState('')

  const load = useCallback(async () => {
    try {
      setData(await get<AvFileIndexStatus>('/api/avfiles/status'))
    } catch {
      /* 保留上一次状态，下个周期重试 */
    }
  }, [])

  useEffect(() => {
    void load()
    const timer = window.setInterval(() => { if (!document.hidden) void load() }, 10_000)
    return () => window.clearInterval(timer)
  }, [load])

  async function trigger(source: string, allowShrink: boolean) {
    const label = SOURCE_LABELS[source] ?? source
    if (allowShrink) {
      const preserved = data?.sources?.[source]?.meta?.preserved ?? 0
      const ok = await confirmDialog(
        `确认已删除文件？将重新完整扫描「${label}」，并按本次结果清理旧缓存中暂缓保留的 ${preserved} 条失效项。自动定时扫描不会执行此操作。`,
      )
      if (!ok) return
    }
    setBusy(`${source}:${allowShrink ? 'prune' : 'sync'}`)
    setMessage('')
    try {
      await post(`/api/avfiles/sync?source=${encodeURIComponent(source)}&wait=false&allowShrink=${allowShrink}`)
      setMessage(`${label}已开始${allowShrink ? '完整扫描与失效项清理' : '同步'}，请稍候刷新状态。`)
      await load()
    } catch (e) {
      setMessage(`${label}触发失败：${(e as Error).message}`)
    } finally {
      setBusy('')
    }
  }

  if (!data) return null
  return (
    <Card className="mt-4">
      <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
        <CardTitle className="flex items-center gap-2">
          <Database size={16} /> AV 文件 Redis 索引
          <Pill tone={data.redisConnected ? 'green' : 'red'}>{data.redisConnected ? '已连接' : '不可用'}</Pill>
        </CardTitle>
        <Button variant="outline" size="sm" onClick={() => void load()}><RefreshCw size={14} /> 刷新状态</Button>
      </CardHeader>
      <CardContent className="space-y-3">
        {!data.redisConnected && <p className="text-sm text-[var(--danger)]">{data.error || 'Redis 不可用'}</p>}
        <p className="text-xs text-[var(--text-muted)]">按番号查询索引 {data.byCodeCount.toLocaleString()} 条。失败时只写 meta，不覆盖 entries/byCode；缩量扫描只更新命中项，不删除旧项。</p>
        {(['everything', '115'] as const).map((source) => {
          const row = data.sources?.[source]
          const meta = row?.meta
          const scanning = !!data.scanning?.[source]
          return (
            <div key={source} className="rounded-lg border border-[var(--border)] p-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="flex flex-wrap items-center gap-2">
                  <span className="text-sm font-medium">{SOURCE_LABELS[source]}</span>
                  <Pill tone={scanning ? 'accent' : meta?.ok ? 'green' : meta ? 'red' : 'neutral'}>
                    {scanning ? '扫描中' : meta?.ok ? '正常' : meta ? '上次失败' : '未扫描'}
                  </Pill>
                  <span className="text-xs text-[var(--text-muted)]">缓存 {(row?.count ?? 0).toLocaleString()} 条</span>
                  {!!meta?.preserved && <Pill tone="accent">暂缓删除 {meta.preserved}</Pill>}
                </div>
                <div className="flex flex-wrap gap-2">
                  <Button variant="outline" size="sm" disabled={!!busy || scanning} onClick={() => void trigger(source, false)}>
                    {busy === `${source}:sync` ? '触发中…' : '立即同步'}
                  </Button>
                  {!!meta?.preserved && (
                    <Button variant="outline" size="sm" disabled={!!busy || scanning} onClick={() => void trigger(source, true)}>
                      <Trash2 size={13} /> 确认后清理失效项
                    </Button>
                  )}
                </div>
              </div>
              <div className="mt-2 grid gap-1 text-xs text-[var(--text-muted)] sm:grid-cols-2 lg:grid-cols-4">
                <span>最后成功：{fmtTime(meta?.lastSuccessAt)}</span>
                <span>本次：+{meta?.added ?? 0} / 更新 {meta?.updated ?? 0} / 删除 {meta?.removed ?? 0}</span>
                <span>未读元数据：{meta?.unreadableMetadataCount ?? 0}</span>
                <span>耗时：{meta ? `${(meta.durationMs / 1000).toFixed(1)}s` : '—'}</span>
              </div>
              {meta?.error && (
                <p className="mt-2 flex items-start gap-1.5 text-xs text-[var(--danger)]"><ShieldAlert size={14} className="mt-0.5 shrink-0" /> {meta.error}</p>
              )}
              {!!meta?.unreadableMetadataSamples?.length && (
                <details className="mt-2 text-xs text-[var(--text-muted)]">
                  <summary className="cursor-pointer">路径已枚举但大小不可读的样例（{meta.unreadableMetadataCount}）</summary>
                  <ul className="mt-1 space-y-1 break-all font-mono text-[11px]">
                    {meta.unreadableMetadataSamples.map((s, i) => <li key={i}>{s}</li>)}
                  </ul>
                </details>
              )}
              {!!meta?.preserved && (
                <p className="mt-2 text-xs text-[var(--warn)]">有 {meta.preserved} 条旧缓存未出现在最近一次完整扫描中；为防接口静默截断，自动同步没有删除它们。只有确认文件已从磁盘/115 删除后才使用“确认后清理失效项”。</p>
              )}
            </div>
          )
        })}
        {message && <p className="text-xs text-[var(--text-muted)]">{message}</p>}
      </CardContent>
    </Card>
  )
}
