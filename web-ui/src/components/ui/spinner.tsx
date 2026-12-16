import { Loader2 } from 'lucide-react'
import { cn } from '../../lib/utils'

export function Spinner({ className }: { className?: string }) {
  return <Loader2 strokeWidth={2.5} className={cn('animate-spin text-[var(--accent)]', className)} />
}