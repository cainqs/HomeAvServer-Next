import { resolveStreamInfo } from './stream'
import { showGlobalToast } from './toast'

export interface OnlinePlayItem {
  id: number
  name: string
}

export interface OnlinePlayerEventDetail {
  items: OnlinePlayItem[]
  startIndex?: number
}

/** 全局在线播放浮层事件：由 App 中的 <OnlinePlayerOverlay /> 监听并按队列播放。 */
export const ONLINE_PLAY_EVENT = 'homeav:online-play'

function baseName(p: string): string {
  return p.split(/[\\/]/).pop() || p
}

/**
 * 手机浏览器无法唤起 PotPlayer / IINA 等本地播放器，改为用 AvPlayer 的 /av/stream/{id}
 * 在浏览器内直接播放。先把本地文件路径解析为 AvPlayer 扫描 id（按原顺序组成播放队列），
 * 再通过全局事件打开在线播放浮层。返回是否成功打开播放器（至少解析到一个文件）。
 */
export async function playOnlinePaths(filePaths: string[]): Promise<boolean> {
  const paths = [...new Set((filePaths ?? []).filter((p) => typeof p === 'string' && p.trim().length > 0))]
  if (paths.length === 0) return false
  const resolved = await Promise.all(
    paths.map(async (path) => {
      try {
        const info = await resolveStreamInfo(path)
        if (!info || typeof info.id !== 'number') return null
        return { path, id: info.id, name: info.name || info.filename || baseName(path) }
      } catch {
        return null
      }
    }),
  )
  const items: OnlinePlayItem[] = resolved
    .filter((r): r is { path: string; id: number; name: string } => r != null)
    .map((r) => ({ id: r.id, name: r.name }))
  if (items.length === 0) {
    showGlobalToast('无法在线播放：文件不在 AvPlayer 索引中，请先到 AvPlayer 页刷新扫描后重试', false)
    return false
  }
  const skipped = paths.length - items.length
  if (skipped > 0) {
    showGlobalToast(`已跳过 ${skipped} 个不在在线播放索引中的文件`, false)
  }
  window.dispatchEvent(new CustomEvent<OnlinePlayerEventDetail>(ONLINE_PLAY_EVENT, { detail: { items } }))
  return true
}
