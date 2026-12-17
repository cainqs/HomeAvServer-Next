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
    <div className="pointer-events-none fixed inset-x-0 bottom-6 z-[9999] flex justify-center px-4">
      <div
        className={cn(
          'pointer-events-auto max-w-xl rounded-lg border px-4 py-2 text-sm shadow-lg backdrop-blur',
          toast.ok
            ? 'border-emerald-500/40 bg-emerald-950/90 text-emerald-200'
            : 'border-red-500/40 bg-red-950/90 text-red-200',
        )}
      >
        {toast.text}
      </div>
    </div>
  )
}
