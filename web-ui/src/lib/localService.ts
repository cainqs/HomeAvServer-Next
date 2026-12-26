import { getDesktopNative } from './desktop'

export interface LocalServiceInfo {
  ok: true
  url: string
  token: string
  port?: number
}

let cached: LocalServiceInfo | null = null
let lastAt = 0
let inflight: Promise<LocalServiceInfo | null> | null = null
let lastMode: string | null = null
let lastError = ''

/**
 * 桌面客户端（HomeAvDesktop client 模式）由原生壳拉起的本机文件服务信息：
 * { url: http://127.0.0.1:<port>, token: <本机令牌> }；普通浏览器 / server 模式返回 null。
 */
export async function getLocalServiceInfo(force = false): Promise<LocalServiceInfo | null> {
  const native = getDesktopNative()
  if (!native || typeof native.getLocalService !== 'function') return null
  const ttl = cached ? 15000 : 3000
  if (!force && lastAt > 0 && Date.now() - lastAt < ttl) return cached
  if (!inflight) {
    inflight = (async () => {
      try {
        const res = await native.getLocalService()
        lastMode = res?.mode ?? null
        lastError = res?.error ?? ''
        if (res && res.ok && res.url && res.token) {
          cached = { ok: true, url: res.url.replace(/\/+$/, ''), token: res.token, port: res.port }
        } else {
          cached = null
        }
      } catch (e) {
        lastMode = null
        lastError = (e as Error)?.message ?? ''
        cached = null
      }
      lastAt = Date.now()
      inflight = null
      return cached
    })()
  }
  return inflight
}

/** 原生壳最近一次返回的运行模式（client / server；普通浏览器为 null）与错误信息。 */
export function getLocalServiceState(): { mode: string | null; error: string } {
  return { mode: lastMode, error: lastError }
}

export function resetLocalServiceCache() {
  cached = null
  lastAt = 0
  lastMode = null
  lastError = ''
}

/**
 * 客户端文件相关 API：桌面客户端 client 模式下全部路由到本机文件服务（本机读写/扫描），
 * 不走服务器文件 API；其余（DB/Redis/Bark/爬虫/115/收藏/在线播放等）仍走服务器。
 */
export function isLocalFileApi(path: string): boolean {
  const p = path.split('?')[0]
  if (p.startsWith('/api/operation/')) {
    return p.slice('/api/operation/'.length).startsWith('lf')
  }
  if (
    p === '/api/hidpp/switch' ||
    p === '/api/hidpp/status' ||
    p === '/api/config-backup/export' ||
    p === '/api/config-backup/restore' ||
    p === '/api/settings' ||
    p === '/api/drives' ||
    p === '/api/browse' ||
    p === '/api/client-files/config' ||
    p.startsWith('/api/drives-config') ||
    p.startsWith('/api/remove-folder/') ||
    p === '/api/rename/execute' ||
    p.startsWith('/api/duplicate/') ||
    p === '/api/manual-rename/list' ||
    p === '/api/manual-rename/execute' ||
    p === '/api/manual-rename/fixcode' ||
    p.startsWith('/api/choosekeep/') ||
    p === '/api/playtab/load' ||
    p === '/api/playtab/delete' ||
    p === '/api/playtab/playlist' ||
    p.startsWith('/api/playtab/playlist/') ||
    p === '/api/playtab/stream' ||
    p === '/api/playrecent/list' ||
    p === '/api/playrecent/move' ||
    p === '/api/playrecent/delete' ||
    p === '/api/codeplay/find' ||
    p === '/api/spotlight/search' ||
    p === '/api/thumbnail' ||
    p === '/api/subtitle/videos' ||
    p === '/api/cover-sync/start' ||
    p === '/api/cover-sync/stop'
  ) {
    return true
  }
  return false
}
