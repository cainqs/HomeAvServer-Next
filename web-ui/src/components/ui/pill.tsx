import type { HTMLAttributes } from 'react'
import { cn } from '../../lib/utils'

type Tone = 'neutral' | 'accent' | 'green' | 'red'

const toneClasses: Record<Tone, string> = {
  neutral: 'bg-[var(--bg-elevated)] text-[var(--text-secondary)]',
  accent: 'bg-[color-mix(in_srgb,var(--accent)_15%,transparent)] text-[var(--accent)]',
  green: 'bg-[color-mix(in_srgb,var(--success)_15%,transparent)] text-[var(--success)]',
  red: 'bg-[color-mix(in_srgb,var(--danger)_15%,transparent)] text-[var(--danger)]',
}

export interface PillProps extends HTMLAttributes<HTMLSpanElement> {
  tone?: Tone
}

/** 带颜色的状态胶囊（比 Badge 多了语义色）。 */
export function Pill({ tone = 'neutral', className, ...props }: PillProps) {
  return (
    <span
      className={cn(
        'inline-flex items-center gap-1 whitespace-nowrap rounded-full border border-[color-mix(in_srgb,currentColor_18%,transparent)] px-2 py-0.5 text-xs font-medium leading-none',
        toneClasses[tone],
        className,
      )}
      {...props}
    />
  )
}