import { cn } from '../lib/utils'

/** 「中字」胶囊角标：表示该文件已有中文字幕（-C / 中文字幕命名约定）。 */
export function ChinesePill({ className }: { className?: string }) {
  return (
    <span
      className={cn(
        'inline-flex shrink-0 items-center rounded-full border border-[var(--warn)]/35 bg-[var(--warn)]/10 px-1.5 py-0.5 text-[10px] font-medium leading-none text-[var(--warn)]',
        className,
      )}
      title="已有中文字幕"
    >
      中字
    </span>
  )
}
