import { useEffect, useRef, useState } from 'react'
import { subscribeGlobalToast, type GlobalToastMessage } from '../lib/toast'
import { cn } from '../lib/utils'

export function GlobalToast() {
  const [toast, setToast] = useState<GlobalToastMessage | null>(null)
  const timer = useRef<number | undefined>(undefined)
  useEffect(() => {
    return subscribeGlobalToast((msg) => {
      setToast(msg)
      window.clearTimeout(timer.current)
      timer.current = window.setTimeout(() => setToast(null), 4000)
    })
  }, [])
  useEffect(() => () => window.clearTimeout(timer.current), [])
  if (!toast) return null
  return (
    <div className="pointer-events-none fixed inset-x-0 bottom-[calc(1.5rem+env(safe-area-inset-bottom))] z-[9999] flex justify-center px-4">
      <div
        className={cn(
          'pointer-events-auto max-w-full rounded-2xl border px-4 py-2 text-[13px] shadow-[var(--shadow-md)] backdrop-blur-2xl sm:max-w-xl sm:rounded-full',
          toast.ok
            ? 'border-[color-mix(in_srgb,var(--success)_40%,transparent)] bg-[color-mix(in_srgb,var(--bg-elevated)_88%,transparent)] text-[var(--text)]'
            : 'border-[color-mix(in_srgb,var(--danger)_50%,transparent)] bg-[color-mix(in_srgb,var(--bg-elevated)_88%,transparent)] text-[var(--danger)]',
        )}
      >
        {toast.text}
      </div>
    </div>
  )
}
