import { Heart } from 'lucide-react'
import { useFavorites, normalizeFavoriteCode } from '../lib/favorites'
import { confirmDialog } from '../lib/confirm'
import { cn } from '../lib/utils'

/** 「收藏」开关按钮：所有展示封面的位置使用；点击只切换收藏，不触发卡片选中/播放。 */
export function FavoriteButton({
  code,
  overlay = false,
  size = 20,
  className,
  batchCodes,
}: {
  code?: string | null
  overlay?: boolean
  size?: number
  className?: string
  /** 多选批量收藏：仅当传入多个番号且点击当前未收藏的卡片时，批量收藏这些番号；点击已收藏无反应。 */
  batchCodes?: string[] | null
}) {
  const { isFavorite, addCodes, removeCodes } = useFavorites()
  if (!code || !code.trim()) return null
  const fav = isFavorite(code)
  const batch = (batchCodes ?? []).map(normalizeFavoriteCode).filter(Boolean)

  async function onClick() {
    if (batch.length > 1) {
      // 批量收藏：点击已收藏卡片无反应；点击未收藏则批量收藏选中番号（不支持批量取消收藏）
      if (fav) return
      const unique = Array.from(new Set(batch))
      await addCodes(unique)
      return
    }
    if (fav) {
      const first = await confirmDialog('确定取消收藏该番号？', {
        title: '取消收藏（1/2）',
        confirmText: '继续',
        cancelText: '取消',
        danger: true,
      })
      if (!first) return
      const second = await confirmDialog('再次确认：取消收藏后将不再参与「猜我喜欢」的收藏偏好。', {
        title: '取消收藏（2/2）',
        confirmText: '确定取消收藏',
        cancelText: '保留收藏',
        danger: true,
      })
      if (!second) return
      await removeCodes([normalizeFavoriteCode(code)])
      return
    }
    await addCodes([normalizeFavoriteCode(code)])
  }

  return (
    <button
      type="button"
      title={fav ? '已收藏（点击取消收藏，需要两次确认）' : batch.length > 1 ? `批量收藏选中的 ${batch.length} 个番号` : '收藏'}
      aria-pressed={fav}
      aria-label={fav ? '取消收藏' : batch.length > 1 ? '批量收藏' : '收藏'}
      onClick={(e) => {
        e.stopPropagation()
        e.preventDefault()
        void onClick()
      }}
      onDoubleClick={(e) => e.stopPropagation()}
      className={cn(
        'inline-flex h-9 w-9 select-none items-center justify-center rounded-full transition-[transform,background-color,color,filter] duration-150 hover:scale-105 active:scale-90 active:brightness-90',
        fav ? 'text-red-500' : 'text-[var(--text-muted)] hover:text-red-400',
        overlay ? 'bg-black/55 backdrop-blur-sm hover:bg-black/70' : 'hover:bg-[var(--bg-hover)]',
        className,
      )}
    >
      <Heart size={size} className={fav ? 'fill-current' : ''} />
    </button>
  )
}
