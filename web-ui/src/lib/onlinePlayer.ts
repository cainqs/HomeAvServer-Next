import { resolveStreamInfo } from './stream'
import { showGlobalToast } from './toast'

export interface OnlinePlayItem {
  id: number
  name: string
  filename?: string
}

export interface OnlinePlayerEventDetail {
  /** 正在解析文件路径：立即弹出播放器并显示加载态，避免点击后长时间无反馈 */
  pending?: boolean
  /** 解析完成后的播放队列 */
  items?: OnlinePlayItem[]
  /** 解析失败/被取消：关闭浮层 */
  cancel?: boolean
  /** 请求序号：关闭或发起新请求后丢弃过期结果 */
  requestId?: number
  /** 加载态显示的标题 */
  title?: string
}

/** 全局在线播放浮层事件：由 App 中的 <OnlinePlayerOverlay /> 监听并按队列播放。 */
export const ONLINE_PLAY_EVENT = 'homeav:online-play'

let activeRequestId = 0

function dispatch(detail: OnlinePlayerEventDetail) {
  if (typeof window === 'undefined') return
  window.dispatchEvent(new CustomEvent<OnlinePlayerEventDetail>(ONLINE_PLAY_EVENT, { detail }))
}

function baseName(p: string): string {
  return p.split(/[\\/]/).pop() || p
}

/** 关闭在线播放（或取消正在解析的请求）。浮层关闭按钮 / Esc 时调用。 */
export function cancelOnlinePlay() {
  activeRequestId += 1
  dispatch({ cancel: true })
}

/**
 * 手机浏览器无法唤起 PotPlayer / IINA 等本地播放器，改为用 AvPlayer 的 /av/stream/{id}
 * 在浏览器内直接播放。先把本地文件路径解析为 AvPlayer 扫描 id（按原顺序组成播放队列）。
 *
 * 点击后立即派发 pending 事件弹出播放器加载态；解析完成再推送播放队列，解析失败则关闭浮层并提示。
 * 返回是否成功解析到至少一个可播放文件。
 */
export async function playOnlinePaths(filePaths: string[]): Promise<boolean> {
  const paths = [...new Set((filePaths ?? []).filter((p) => typeof p === 'string' && p.trim().length > 0))]
  if (paths.length === 0) return false
  const requestId = ++activeRequestId
  const title = paths.length > 1 ? `在线播放（${paths.length} 个）` : baseName(paths[0])
  // 先弹出播放器（加载态），解析在后台进行——网络/服务慢时用户也能立刻看到反馈
  dispatch({ pending: true, requestId, title })

  const resolveOne = async (path: string) => {
    try {
      const info = await resolveStreamInfo(path)
      if (!info || typeof info.id !== 'number') return null
      return { path, id: info.id, name: info.name || info.filename || baseName(path), filename: info.filename }
    } catch {
      return null
    }
  }
  // 并发解析所有路径；首项先就绪时立即起播，其余队列补齐后再更新（避免多文件时等全部解析完才出画面）
  const tasks = paths.map(resolveOne)
  const first = await tasks[0]
  if (requestId !== activeRequestId) return false

  if (paths.length === 1) {
    if (!first) {
      dispatch({ cancel: true })
      showGlobalToast('无法在线播放：文件不在 AvPlayer 索引中，请先到 AvPlayer 页刷新扫描后重试', false)
      return false
    }
    dispatch({ items: [{ id: first.id, name: first.name, filename: first.filename }], requestId })
    return true
  }

  if (first) {
    dispatch({ items: [{ id: first.id, name: first.name, filename: first.filename }], requestId })
  }
  const rest = await Promise.all(tasks.slice(1))
  if (requestId !== activeRequestId) return false

  const items: OnlinePlayItem[] = [first, ...rest]
    .filter((r): r is { path: string; id: number; name: string; filename: string | undefined } => r != null)
    .map((r) => ({ id: r.id, name: r.name, filename: r.filename }))
  if (items.length === 0) {
    dispatch({ cancel: true })
    showGlobalToast('无法在线播放：文件不在 AvPlayer 索引中，请先到 AvPlayer 页刷新扫描后重试', false)
    return false
  }
  const skipped = paths.length - items.length
  if (skipped > 0) {
    showGlobalToast(`已跳过 ${skipped} 个不在在线播放索引中的文件`, false)
  }
  dispatch({ items, requestId })
  return true
}
