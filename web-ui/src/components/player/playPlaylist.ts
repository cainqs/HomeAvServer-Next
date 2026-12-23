import { post } from '../../api/client'
import {
  detectOs,
  isMobileBrowser,
  localPlayFailMessage,
  localPlayListSuccessMessage,
  localPlaySuccessMessage,
  playLocal,
  setMountRoot,
  toWindowsPath,
  windowsToLocalPath,
} from './playLocal'
import { getDesktopNative } from '../../lib/desktop'
import { playOnlinePaths } from '../../lib/onlinePlayer'
import { copyText } from '../../lib/clipboard'

export interface PlaylistTarget {
  /** 交给 playLocal 的 deep-link 目标：mac = 本地 .m3u 文件路径，win = HTTP .m3u URL。 */
  link: string
  count: number
}

/**
 * 把文件列表变成真实播放列表（后端生成 .m3u），返回应 deep-link 的目标；不支持或失败返回 null。
 *  - macOS (IINA)：后端写本地临时 .m3u 返回文件路径，iina:// 打开该文件。
 *    IINA 对 .m3u 特殊处理（shouldAutoLoadFiles=false），不会自动加载同目录所有视频，
 *    播放列表 = 精确的选中文件，顺序一致。
 *  - Windows (PotPlayer)：后端把条目生成为直连 Management 端口的 HTTP 流地址
 *    http://<host>:3200/api/playtab/stream?file=<服务器本地路径>（PotPlayer 实测对 http 清单里的
 *    本地盘符路径 G:\... 不认；对 http 流可靠，且必须 Kestrel 直连、不能经门户代理），
 *    后端返回 m3uBaseUrl（直连 3200）供这里拼 m3u 链接，PotPlayer 拉取清单后逐条拉 http 流播放。
 *    potplayer:// 原生 scheme 对 http 深链可靠，无需 launcher。
 * 其他 OS / 接口失败返回 null，调用方回退旧的「第 1 个 + 剪贴板」逻辑。
 */
export async function buildPlaylist(filePaths: string[]): Promise<PlaylistTarget | null> {
  if (filePaths.length === 0) return null
  const os = detectOs()
  if (os !== 'mac' && os !== 'win') return null
  // win：原样发给后端反解（服务器本地路径 → G:\...，Windows 原生路径 → 原样）；
  // mac：Windows 路径先转成客户端本机本地路径（headless 场景文件路径本来就是本地路径，原样透传）。
  const payload = os === 'win' ? filePaths : filePaths.map((p) => windowsToLocalPath(p))
  try {
    const res = await post<{
      playlistPath?: string
      playlistId?: string
      mountRoot?: string | null
      m3uBaseUrl?: string
      playlistUrl?: string
    }>('/api/playtab/playlist', { files: payload, os })
    // 顺带缓存服务器挂载根目录，供剪贴板/兜底反解用。
    setMountRoot(res.mountRoot)
    if (os === 'win') {
      // 客户端本机文件服务：返回本机临时 .m3u 文件路径，PotPlayer 直接打开本地文件播放本地路径
      if (res.playlistPath) return { link: res.playlistPath, count: payload.length }
      if (!res.playlistId) return null
      if (res.playlistUrl) return { link: res.playlistUrl, count: payload.length }
      // 服务端场景：直连 Management 端口拉 m3u（PotPlayer 对门户代理不认，Kestrel 直连才稳）
      const base = res.m3uBaseUrl || location.origin
      return { link: `${base}/api/playtab/playlist/${res.playlistId}.m3u`, count: payload.length }
    }
    if (!res.playlistPath) return null
    return { link: res.playlistPath, count: payload.length }
  } catch {
    return null
  }
}

/**
 * 播放一组本地文件：Windows 桌面客户端直接用本机 PotPlayer 打开原始文件路径（不做 m3u/HTTP 中转，
 * 与资源管理器双击打开一致）；其它情况回退生成播放列表。
 */
export async function playLocalList(filePaths: string[]): Promise<boolean> {
  if (!filePaths || filePaths.length === 0) return false
  if (isMobileBrowser()) return playOnlinePaths(filePaths)
  const os = detectOs()
  const native = getDesktopNative()
  if (os === 'win' && native && typeof native.playLocalPaths === 'function' && filePaths.every((p) => !/^https?:\/\//i.test(p))) {
    try { if (await native.playLocalPaths(filePaths)) return true } catch { /* fallback */ }
  }
  const target = await buildPlaylist(filePaths)
  if (target) return playLocal(target.link)
  return false
}

/**
 * 单文件本地播放。
 *  - macOS (IINA)：IINA 对单文件 deep-link 也会触发「同目录自动加载」（playlistAutoAdd 默认开），
 *    所以走 1 项 .m3u 让播放列表精确 = 该文件。
 *  - Windows (PotPlayer)：单文件也走后端 HTTP .m3u（potplayer://http://.../playlist/{id}.m3u）。
 *    PotPlayer 原生 potplayer:// 对 http 深链可靠；清单条目是 http 流地址
 *    （/api/playtab/stream?file=...，后端流式回源），文件名不进 URL、不做盘符反解，
 *    彻底避开「本地盘符路径放 http 清单不认」+「中文/空格进 URL 被转码」两个坑。
 *    接口失败才退回 potplayer://G:/... 盘符直连（仅 ASCII 路径可靠）。
 *  - 其它 OS / 接口失败回退直接 deep-link。
 */
export async function playSingleLocal(filePath: string): Promise<boolean> {
  if (!filePath) return false
  if (isMobileBrowser()) return playOnlinePaths([filePath])
  const os = detectOs()
  if (os === 'win') {
    const native = getDesktopNative()
    if (native && typeof native.playLocalPaths === 'function' && !/^https?:\/\//i.test(filePath)) {
      try { if (await native.playLocalPaths([filePath])) return true } catch { /* fallback */ }
    }
    const target = await buildPlaylist([filePath])
    if (target) return playLocal(target.link)
    // 兜底：Windows 原生路径（Everything 番号定位 O:\...）toWindowsPath 原样透传；服务器本地路径反解成盘符。
    return playLocal(toWindowsPath(filePath))
  }
  if (os === 'mac') {
    const target = await buildPlaylist([filePath])
    if (target) return playLocal(target.link)
    return playLocal(filePath)
  }
  return playLocal(filePath)
}

/**
 * 播放一组路径的统一入口（页面共用）：
 *  - 手机/平板：解析为 AvPlayer 流并打开浏览器内在线播放浮层。
 *  - 桌面：多文件优先生成播放列表（失败时回退「第 1 个 + 其余路径复制到剪贴板」），单文件直接拉起本地播放器。
 * 返回是否成功播放与给用户看的提示文案。
 */
export async function playPaths(filePaths: string[]): Promise<{ ok: boolean; message: string }> {
  const list = (filePaths ?? []).filter(Boolean)
  if (list.length === 0) return { ok: false, message: '' }
  if (isMobileBrowser()) {
    const ok = await playOnlinePaths(list)
    return { ok, message: ok ? (list.length > 1 ? localPlayListSuccessMessage(list.length) : localPlaySuccessMessage()) : localPlayFailMessage() }
  }
  if (list.length > 1) {
    const ok = await playLocalList(list)
    if (ok) return { ok: true, message: localPlayListSuccessMessage(list.length) }
  }
  const ok = await playSingleLocal(list[0])
  if (list.length > 1) {
    const rest = toClipboardPaths(list.slice(1)).join('\n')
    copyText(rest)
    return {
      ok,
      message: `已在本地打开第 1 个，剩余 ${list.length - 1} 个路径已复制到剪贴板${ok ? '' : `（${localPlayFailMessage()}）`}`,
    }
  }
  return { ok, message: ok ? localPlaySuccessMessage() : localPlayFailMessage() }
}

/**
 * 剪贴板兜底路径：Windows 端转成盘符路径（G:\...），让复制出来的路径在 Windows 上可用；其它 OS 原样。
 */
export function toClipboardPaths(filePaths: string[]): string[] {
  if (detectOs() === 'win') {
    return filePaths.map((p) => toWindowsPath(p))
  }
  return filePaths
}
