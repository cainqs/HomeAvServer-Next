export type Os = 'mac' | 'win' | 'linux' | 'unknown'

const MOUNT_PREFIX_KEY = 'homeserver_mount_prefix'

/** 通过 navigator.userAgent 推断当前访问网页的操作系统。 */
export function detectOs(): Os {
  const ua = navigator.userAgent.toLowerCase()
  if (ua.includes('mac')) return 'mac'
  if (ua.includes('win')) return 'win'
  if (ua.includes('linux') || ua.includes('x11')) return 'linux'
  return 'unknown'
}

/**
 * 用户本地挂载点前缀：从 localStorage 读；空则返回 null，让 windowsToLocalPath 自动探测。
 * 例如 Mac 上 Windows 共享挂在 "/path/to/mnt" 时，设 "mntPrefix"="/path/to/mnt"，
 * 这样 O:\Keep\file.mkv → /path/to/mnt/O/Keep/file.mkv。
 */
export function getMountPrefix(): string | null {
  try {
    const v = localStorage.getItem(MOUNT_PREFIX_KEY)
    return v && v.trim() ? v.trim().replace(/\/+$/, '') : null
  } catch {
    return null
  }
}

export function setMountPrefix(prefix: string | null) {
  try {
    if (!prefix || !prefix.trim()) {
      localStorage.removeItem(MOUNT_PREFIX_KEY)
    } else {
      localStorage.setItem(MOUNT_PREFIX_KEY, prefix.trim().replace(/\/+$/, ''))
    }
  } catch {
    /* ignore */
  }
}

// 服务器报告的挂载根目录（ManagementSetting.MountRoot，如 /Users/example/mnt），
// 用于把服务器本地路径反解回 Windows 盘符路径（Windows 浏览器 + PotPlayer 场景）。
let cachedMountRoot: string | null = null

export function setMountRoot(root: string | null | undefined) {
  cachedMountRoot = root && root.trim() ? root.trim().replace(/\/+$/, '') : null
}

export function getMountRoot(): string | null {
  return cachedMountRoot
}

/**
 * 把服务器本地路径反解成 Windows 盘符路径：/Users/.../mnt/G/Keep/a.mp4 → G:\Keep\a.mp4。
 * 依据服务器返回的 mountRoot（公共父目录，去掉后首段即盘符）。Windows 原生路径
 * （O:\Keep\...，Everything 番号定位）不匹配则原样返回，交给 Windows 本机 PotPlayer。
 */
export function toWindowsPath(localPath: string, root: string | null = cachedMountRoot): string {
  if (!localPath || !root) return localPath
  const r = root.replace(/\/+$/, '')
  if (localPath.startsWith(r + '/')) {
    const rel = localPath.slice(r.length + 1)
    const idx = rel.indexOf('/')
    if (idx > 0) {
      const drive = rel.slice(0, idx).toUpperCase()
      return `${drive}:\\${rel.slice(idx + 1).replace(/\//g, '\\')}`
    }
  }
  return localPath
}

/** 把服务器挂载路径（.../mnt/G/Keep/a.mkv）反解成 Windows 盘符路径（G:\Keep\a.mkv）；非该形式原样返回。 */
export function serverPathToWindowsPath(serverPath: string): string {
  if (!serverPath) return serverPath
  const m = serverPath.match(/^(?:.*\/)?mnt\/([A-Za-z])\/(.*)$/)
  if (!m) return serverPath
  return `${m[1].toUpperCase()}:\\${m[2].replace(/\//g, '\\')}`
}

/**
 * 把 Windows 路径 (O:\Keep\file.mkv) 转成 Mac/Linux 上能访问的本地路径。
 * 挂载约定：Windows 上的每个盘符作为一个 mount point，例如 O: → /Users/me/mnt/O
 * 那么 O:\Keep\file.mkv → /Users/me/mnt/O/Keep/file.mkv。
 *  - 已传 mountPrefix（用户在 localStorage 设置）：直接拼。
 *  - 未传：依次尝试 /Volumes/{folder}、/Volumes/{drive}/{folder}，再 fallback 到
 *    /{drive}/{folder}。
 */
export function windowsToLocalPath(winPath: string): string {
  if (!winPath) return winPath
  if (winPath.startsWith('/')) return winPath
  const m = winPath.match(/^([A-Za-z]):\\([^\\]+)(.*)$/)
  if (!m) return winPath
  const drive = m[1].toUpperCase()
  const folder = m[2]
  const rest = m[3].replace(/\\/g, '/')

  const prefix = getMountPrefix()
  if (prefix) {
    return `${prefix}/${drive}/${folder}${rest}`
  }

  // 默认猜测：Finder 标准挂载 /Volumes/{share}；最常见的还有 /Volumes/{drive}/{folder}
  return `/Volumes/${drive}/${folder}${rest}`
}

/**
 * 按 OS 选择本地播放器的 deep-link 协议。
 *  - Windows: PotPlayer / VLC 注册 potplayer:// / vlc://
 *  - macOS:   IINA / VLC 注册 iina:// / vlc://
 *  - Linux:   VLC 注册 vlc://
 * 兜底回 file://，浏览器一般会拒绝打开，但路径仍可被复制。
 */
export function deepLinkFor(filePath: string, os: Os = detectOs()): string {
  switch (os) {
    case 'win':
      return `potplayer://${filePath.replace(/\\/g, '/')}`
    case 'mac': {
      // Windows 路径 (来自 server) → 本地挂载点，再走 iina://
      // IINA 官方 scheme：iina://open?url=<URL>，本地 file:// 也走这个
      const local = windowsToLocalPath(filePath)
      return `iina://open?url=file://${encodeURI(local)}`
    }
    case 'linux': {
      const local = windowsToLocalPath(filePath)
      return `vlc://${local}`
    }
    default:
      return `file://${filePath}`
  }
}

/**
 * 触发一次 deep-link 打开本地文件。返回是否触发了点击事件。
 * 浏览器对非 http(s) scheme 的弹窗会拦截，故用隐藏 <a> 元素 click() 绕过。
 */
/** 手机/平板浏览器：没有桌面播放器，也不允许跳转自定义协议。 */
export function isMobileBrowser(): boolean {
  if (typeof navigator === 'undefined') return false
  const ua = navigator.userAgent
  if (/iPhone|iPod|Android/i.test(ua)) return true
  if (/iPad/i.test(ua)) return true
  // iPadOS 13+ 的 UA 伪装成 Macintosh，用触点数量区分
  if (/Macintosh/i.test(ua) && navigator.maxTouchPoints > 1) return true
  return false
}

import { getDesktopNative } from '../../lib/desktop'
import { playOnlinePaths } from '../../lib/onlinePlayer'

export const LOCAL_PLAY_MOBILE_HINT =
  '手机浏览器无法唤起本地播放器（PotPlayer/IINA），已改为浏览器内在线播放。'

/** 本地/在线播放成功时给用户看的提示（手机走在线播放，桌面走本地播放器）。 */
export function localPlaySuccessMessage(): string {
  return isMobileBrowser() ? '已打开在线播放（浏览器内播放）' : '已在本地打开播放器'
}

/** 多文件播放成功提示（手机为在线播放队列，桌面为本地播放器列表）。 */
export function localPlayListSuccessMessage(count: number): string {
  return isMobileBrowser()
    ? `已打开在线播放队列（${count} 个）`
    : `已按选中顺序打开本地播放器（${count} 个）`
}

/** 本地播放失败时给用户看的提示（手机与桌面不同）。 */
export function localPlayFailMessage(): string {
  return isMobileBrowser()
    ? '无法在线播放：文件不在 AvPlayer 索引中，请先到 AvPlayer 页刷新扫描后重试'
    : '浏览器拦截了播放器启动，请确认已注册对应协议'
}

export function playLocal(filePath: string): boolean {
  if (!filePath) return false
  if (isMobileBrowser()) {
    // 手机/平板：无法唤起本地播放器，改为打开在线播放浮层（AvPlayer 流）
    void playOnlinePaths([filePath])
    return true
  }
  try {
    const native = getDesktopNative()
    if (native && native.platform === 'windows' && typeof native.playLocalPath === 'function' && !/^https?:\/\//i.test(filePath)) {
      void native.playLocalPath(filePath)
      return true
    }
  } catch { /* ignore */ }
  const link = deepLinkFor(filePath)
  const a = document.createElement('a')
  a.href = link
  a.style.display = 'none'
  document.body.appendChild(a)
  a.click()
  document.body.removeChild(a)
  return true
}
