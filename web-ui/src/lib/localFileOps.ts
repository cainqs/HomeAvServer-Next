import { getDesktopNative } from './desktop'
import { get } from '../api/client'
import { setMountRoot, getMountRoot, toWindowsPath } from '../components/player/playLocal'

/**
 * Windows 桌面壳（client 模式）下，文件在本机（G:\ …），应直接对本机文件做操作，
 * 而不是绕到 Mac server 的 SMB 挂载。这里封装「本机文件操作」的路由与路径反解。
 */

/** 是否在 Windows 桌面壳里（可对本机文件做本地操作）。 */
export function isLocalClient(): boolean {
  return getDesktopNative()?.platform === 'windows'
}

let mountRootReady: Promise<void> | null = null

/** 确保服务器挂载根目录已就绪，用于把引擎路径反解回 Windows 盘符路径。 */
async function ensureMountRoot(): Promise<void> {
  if (getMountRoot()) return
  if (!mountRootReady) {
    mountRootReady = (async () => {
      try {
        const res = await get<{ mountRoot?: string | null }>('/api/drives-config')
        setMountRoot(res?.mountRoot)
      } catch {
        /* 反解失败则保持原路径，交给后续白名单校验兜底 */
      }
    })()
  }
  await mountRootReady
}

async function toLocalPaths(enginePaths: string[]): Promise<string[]> {
  await ensureMountRoot()
  return enginePaths.map((p) => toWindowsPath(p))
}

/** 本机删除文件（仅 Windows 壳内有效）。 */
export async function deleteLocal(enginePaths: string[]): Promise<{ deleted: number; failed: string[] }> {
  const n = getDesktopNative()
  if (!n || n.platform !== 'windows') return { deleted: 0, failed: ['仅 Windows 客户端支持本机删除'] }
  const locals = await toLocalPaths(enginePaths)
  const res = await n.deleteFiles(locals)
  return { deleted: res.deleted ?? 0, failed: res.failed ?? [] }
}

/** 本机播放列表（仅 Windows 壳内有效）；handled=false 表示当前环境不适用，需走旧逻辑。 */
export async function openLocalPlaylistLocal(enginePaths: string[]): Promise<{ handled: boolean; ok: boolean }> {
  const n = getDesktopNative()
  if (!n || n.platform !== 'windows') return { handled: false, ok: false }
  const locals = await toLocalPaths(enginePaths)
  const res = await n.openLocalPlaylist(locals)
  return { handled: true, ok: !!res?.ok }
}
