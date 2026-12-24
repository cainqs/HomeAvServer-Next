import { useOperation } from '../api/useOperation'

export function OperationProgress({
  opId,
  onFinished,
}: {
  opId: string | null | undefined
  onFinished?: (status: 'done' | 'error') => void
}) {
  const { data } = useOperation(opId)
  if (!opId || !data) return null

  const total = data.total ?? 0
  const pct = total > 0 ? Math.round(((data.current ?? 0) / total) * 100) : 0
  const isDone = data.status === 'done' || data.status === 'error'

  if (isDone && onFinished) {
    // notify parent once, asynchronously to avoid setState-in-render
    queueMicrotask(() => onFinished(data.status as 'done' | 'error'))
  }

  return (
    <div className="rounded-lg border border-[var(--border)] bg-[var(--bg-card)] p-4">
      <div className="mb-2 flex flex-wrap items-center justify-between gap-2 text-sm">
        <span className={data.status === 'error' ? 'text-[var(--danger)]' : 'text-[var(--text)]'}>
          {data.currentInfo ?? data.status ?? ''}
        </span>
        <span className="text-[var(--text-muted)]">
          {data.current ?? 0}/{data.total ?? 0}
        </span>
      </div>
      <div className="h-2 overflow-hidden rounded-full bg-[var(--bg-hover)]">
        <div
          className="h-full bg-[var(--accent)] transition-all"
          style={{ width: `${data.status === 'error' ? 100 : pct}%` }}
        />
      </div>
      {data.logs && data.logs.length > 0 && (
        <pre className="mt-3 max-h-64 overflow-y-auto whitespace-pre-wrap text-xs leading-5 text-[var(--text-muted)]">
          {data.logs.join('\n')}
        </pre>
      )}
    </div>
  )
}
