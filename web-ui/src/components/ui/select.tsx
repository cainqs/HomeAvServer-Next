import type { SelectHTMLAttributes } from 'react'
import { cn } from '../../lib/utils'

const CHEVRON =
  'url("data:image/svg+xml,%3Csvg xmlns=%22http://www.w3.org/2000/svg%22 width=%2216%22 height=%2216%22 viewBox=%220 0 24 24%22 fill=%22none%22 stroke=%22%239aa2b1%22 stroke-width=%222%22 stroke-linecap=%22round%22 stroke-linejoin=%22round%22%3E%3Cpath d=%22m6 9 6 6 6-6%22/%3E%3C/svg%3E")'

export function Select({ className, children, ...props }: SelectHTMLAttributes<HTMLSelectElement>) {
  return (
    <select
      className={cn(
        'h-9 w-full cursor-pointer appearance-none rounded-[9px] border border-[var(--border)] bg-[var(--bg-input)] bg-no-repeat py-1 pl-3 pr-8 text-[13px] text-[var(--text)] transition [background-position:right_0.5rem_center] hover:border-[var(--border-strong)] focus:border-[var(--accent)] focus:outline-none focus:ring-2 focus:ring-[var(--ring)] disabled:cursor-not-allowed disabled:opacity-50',
        className,
      )}
      style={{ backgroundImage: CHEVRON }}
      {...props}
    >
      {children}
    </select>
  )
}