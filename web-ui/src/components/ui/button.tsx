import type { ButtonHTMLAttributes } from 'react'
import { cn } from '../../lib/utils'

type Variant = 'default' | 'secondary' | 'outline' | 'ghost' | 'danger'
type Size = 'sm' | 'md' | 'lg'

const variantClasses: Record<Variant, string> = {
  default:
    'bg-[var(--accent-solid)] text-white shadow-[0_1px_0_rgb(255_255_255/0.14)_inset,0_1px_2px_rgb(0_0_0/0.35)] hover:bg-[var(--accent)] hover:brightness-110 hover:shadow-[0_0_0_1px_color-mix(in_srgb,var(--accent)_55%,transparent),0_2px_12px_color-mix(in_srgb,var(--accent)_50%,transparent)] active:bg-[var(--accent-solid)] active:brightness-90 active:shadow-[0_1px_2px_rgb(0_0_0/0.35)_inset]',
  secondary:
    'bg-[var(--bg-elevated)] text-[var(--text)] border border-[var(--border)] hover:border-[var(--accent)] hover:bg-[var(--accent-soft)] hover:text-[var(--accent)] hover:shadow-[0_0_0_1px_color-mix(in_srgb,var(--accent)_35%,transparent),0_2px_10px_color-mix(in_srgb,var(--accent)_22%,transparent)] active:border-[var(--accent-solid)] active:bg-[var(--accent-solid)] active:text-white',
  outline:
    'border border-[var(--border)] bg-transparent text-[var(--text-secondary)] hover:border-[var(--accent)] hover:bg-[var(--accent-soft)] hover:text-[var(--accent)] hover:shadow-[0_0_0_1px_color-mix(in_srgb,var(--accent)_35%,transparent),0_2px_10px_color-mix(in_srgb,var(--accent)_22%,transparent)] active:border-[var(--accent-solid)] active:bg-[var(--accent-solid)] active:text-white',
  ghost:
    'bg-transparent text-[var(--text-muted)] hover:bg-[var(--accent-soft)] hover:text-[var(--accent)] active:bg-[var(--accent)] active:text-white',
  danger:
    'bg-[var(--danger-solid)] text-white shadow-[0_1px_0_rgb(255_255_255/0.12)_inset,0_1px_2px_rgb(0_0_0/0.35)] hover:bg-[var(--danger)] hover:brightness-110 hover:shadow-[0_2px_10px_color-mix(in_srgb,var(--danger)_40%,transparent)] active:bg-[var(--danger-solid)] active:brightness-90',
}

const sizeClasses: Record<Size, string> = {
  // 手机竖屏触摸目标约 36–40px，桌面端（md+）保持原有紧凑高度
  sm: 'h-9 px-3 text-[12px] md:h-7 md:px-2.5',
  md: 'h-10 px-3.5 text-[13px] md:h-9',
  lg: 'h-11 px-4.5 text-[14px] md:h-10',
}

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: Variant
  size?: Size
}

export function Button({ variant = 'default', size = 'md', className, ...props }: ButtonProps) {
  return (
    <button
      className={cn(
        'inline-flex shrink-0 select-none items-center justify-center gap-1.5 whitespace-nowrap rounded-[9px] font-medium transition-[background-color,border-color,color,filter,transform,box-shadow] duration-150 ease-out hover:-translate-y-px active:translate-y-0 active:scale-[0.95] active:duration-75 disabled:cursor-not-allowed disabled:opacity-50 disabled:hover:translate-y-0 disabled:active:scale-100',
        'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[var(--ring)] focus-visible:ring-offset-2 focus-visible:ring-offset-[var(--bg)]',
        variantClasses[variant],
        sizeClasses[size],
        className,
      )}
      {...props}
    />
  )
}