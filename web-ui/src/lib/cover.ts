import { getLocalServiceInfo } from './localService'

/** Route hotlink-protected remote covers through the server-side /api/image proxy. */
export function coverUrl(url: string | null | undefined): string {
  if (!url) return ''
  if (/^https?:\/\//i.test(url)) return `/api/image?url=${encodeURIComponent(url)}`
  return url
}

// 本地同名封面缓存：filePath -> blob object URL（成功后缓存；缺失不缓存，补封面后下次可重新读取）
const localCoverCache = new Map<string, string>()
const localCoverInflight = new Map<string, Promise<string | null>>()

function authToken(): string {
  try { return localStorage.getItem('avAuthToken') ?? '' } catch { return '' }
}

/** 读取视频同目录同名 .jpg/.jpeg/.png；服务端走同源，桌面客户端 client 模式走本机文件服务。 */
export async function fetchLocalCover(filePath: string): Promise<string | null> {
  if (!filePath) return null
  const cached = localCoverCache.get(filePath)
  if (cached) return cached
  const pending = localCoverInflight.get(filePath)
  if (pending) return pending
  const task = (async () => {
    try {
      const local = await getLocalServiceInfo()
      const base = local?.url ? local.url.replace(/\/+$/, '') : ''
      const headers: Record<string, string> = {}
      const token = authToken()
      if (token) headers['X-Auth-Token'] = token
      if (local?.token) headers['X-Local-Token'] = local.token
      const res = await fetch(`${base}/api/local-cover?file=${encodeURIComponent(filePath)}`, { headers })
      if (!res.ok) return null
      const blob = await res.blob()
      if (!blob.size) return null
      const objectUrl = URL.createObjectURL(blob)
      localCoverCache.set(filePath, objectUrl)
      return objectUrl
    } catch {
      return null
    } finally {
      localCoverInflight.delete(filePath)
    }
  })()
  localCoverInflight.set(filePath, task)
  return task
}

/** 本地同名封面解码失败时移除缓存，避免下次仍使用坏图。 */
export function invalidateLocalCover(filePath: string) {
  const url = localCoverCache.get(filePath)
  if (url) {
    try { URL.revokeObjectURL(url) } catch { /* ignore */ }
    localCoverCache.delete(filePath)
  }
}
