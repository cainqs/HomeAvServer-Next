import { Heart } from 'lucide-react'
import { useFavorites } from '../lib/favorites'
import { cn } from '../lib/utils'

/** 「喜爱」开关按钮：所有展示封面的位置使用；点击只切换喜爱，不触发卡片选中/播放。 */
export function FavoriteButton({
  code,
  overlay = false,
  size = 16,
  className,
}: {
  code?: string | null
  overlay?: boolean
  size?: number
  className?: string
}) {
  const { isFavorite, toggle } = useFavorites()
  if (!code || !code.trim()) return null
  const fav = isFavorite(code)
  return (
    <button
      type="button"
      title={fav ? '取消喜爱' : '加入喜爱'}
      aria-pressed={fav}
      aria-label={fav ? '取消喜爱' : '加入喜爱'}
      onClick={(e) => {
        e.stopPropagation()
        e.preventDefault()
        void toggle(code)
      }}
      onDoubleClick={(e) => e.stopPropagation()}
      className={cn(
        'inline-flex h-7 w-7 items-center justify-center rounded-full transition-colors',
        fav ? 'text-red-500' : 'text-[var(--text-muted)] hover:text-red-400',
        overlay ? 'bg-black/55 backdrop-blur-sm hover:bg-black/70' : 'hover:bg-[var(--bg-hover)]',
        className,
      )}
    >
      <Heart size={size} className={fav ? 'fill-current' : ''} />
    </button>
  )
}
