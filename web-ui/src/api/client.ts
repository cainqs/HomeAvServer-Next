import { getLocalServiceInfo, getLocalServiceState, isLocalFileApi } from '../lib/localService'

async function parseError(res: Response): Promise<never> {
  let message = `HTTP ${res.status}`
  try {
    const data = await res.json()
    if (data && typeof data.error === 'string') message = data.error
  } catch {
    /* non-JSON error body */
  }
  throw new Error(message)
}

const TOKEN_KEY = 'avAuthToken'

// 取本机已保存的访问令牌（不存在返回空串）
function storedToken(): string {
  try {
    return localStorage.getItem(TOKEN_KEY) ?? ''
  } catch {
    return ''
  }
}

// 401 时向用户索要令牌（或清除已存的错误令牌重输）；用户取消返回 null
function promptForToken(): string | null {
  try {
    const entered = window.prompt('该服务已开启访问令牌认证，请输入访问令牌：')
    if (entered == null) return null
    const token = entered.trim()
    if (token) localStorage.setItem(TOKEN_KEY, token)
    return token || null
  } catch {
    return null
  }
}

export async function api<T>(path: string, init?: RequestInit): Promise<T> {
  const isFormData = typeof FormData !== 'undefined' && init?.body instanceof FormData

  // 桌面客户端 client 模式：文件相关 API 优先路由到本机文件服务（本机读写/扫描），
  // 同时把服务器访问令牌一并带上，供本机服务向服务器取 DB 元数据。
  const localRoute = isLocalFileApi(path)
  const local = localRoute ? await getLocalServiceInfo() : null
  if (localRoute && !local) {
    const { mode, error } = getLocalServiceState()
    if (mode === 'client') {
      // 客户端模式下文件操作必须在本机执行：本机文件服务不可用时明确报错，绝不回退到服务器文件 API
      throw new Error(`本机文件服务未就绪${error ? `：${error}` : ''}`)
    }
  }
  if (local) {
    const buildLocalHeaders = (info: { url: string; token: string }): HeadersInit => {
      const token = storedToken()
      return {
        ...(isFormData ? {} : { 'Content-Type': 'application/json' }),
        ...(token ? { 'X-Auth-Token': token } : {}),
        'X-Local-Token': info.token,
        ...((init?.headers as Record<string, string>) ?? {}),
      }
    }
    let res: Response
    try {
      res = await fetch(`${local.url}${path}`, { cache: 'no-store', ...init, headers: buildLocalHeaders(local) })
    } catch (e) {
      // 本机服务可能已重启（端口/token 变化）：刷新一次信息后重试
      const refreshed = await getLocalServiceInfo(true)
      if (!refreshed) {
        const { error } = getLocalServiceState()
        throw new Error(`本机文件服务未就绪：${error || (e as Error).message}`)
      }
      res = await fetch(`${refreshed.url}${path}`, { cache: 'no-store', ...init, headers: buildLocalHeaders(refreshed) })
    }
    if (res.status === 401) {
      // 本机服务重启后 token 可能变化：刷新一次本机服务信息再重试
      const refreshed = await getLocalServiceInfo(true)
      if (refreshed) {
        res = await fetch(`${refreshed.url}${path}`, { ...init, headers: buildLocalHeaders(refreshed) })
      }
    }
    if (!res.ok) await parseError(res)
    if (res.status === 204) return undefined as T
    return (await res.json()) as T
  }

  // 合并 headers：Token 优先级最高，保证 401 重试时带上新令牌
  const buildHeaders = (extraToken?: string): HeadersInit => {
    const token = extraToken ?? storedToken()
    // multipart（FormData）时不要强制 Content-Type: application/json —— 边界由浏览器生成；
    // 否则上传接口会因为强行序列化而失败。
    return {
      ...(isFormData ? {} : { 'Content-Type': 'application/json' }),
      ...(token ? { 'X-Auth-Token': token } : {}),
      ...((init?.headers as Record<string, string>) ?? {}),
    }
  }

  let res = await fetch(path, { cache: 'no-store', ...init, headers: buildHeaders() })

  // 401 且本机无有效令牌（或此前存的错了）：索要一次并重试
  if (res.status === 401) {
    const token = promptForToken()
    if (token != null) {
      res = await fetch(path, { cache: 'no-store', ...init, headers: buildHeaders(token) })
      if (res.status === 401) {
        // 重试仍失败：清掉存错的令牌，避免下次无限带错令牌
        try { localStorage.removeItem(TOKEN_KEY) } catch { /* ignore */ }
        await parseError(res)
      }
    } else {
      await parseError(res)
    }
  }

  if (!res.ok) await parseError(res)
  if (res.status === 204) return undefined as T
  const text = await res.text()
  if (!text) return undefined as T
  return JSON.parse(text) as T
}

function fileNameFromDisposition(header: string, fallback: string): string {
  const utf8 = header.match(/filename\*=UTF-8''([^;]+)/i)
  if (utf8?.[1]) {
    try {
      return decodeURIComponent(utf8[1].trim().replace(/^"|"$/g, ''))
    } catch {
      /* fall through */
    }
  }
  const plain = header.match(/filename="?([^";]+)"?/i)
  return plain?.[1]?.trim() || fallback
}

/** 从服务器下载文件（始终走服务器，不路由到客户端本机文件服务）；返回实际保存的文件名。 */
export async function downloadServerFile(path: string, fallbackName: string): Promise<string> {
  const request = (token: string) => fetch(path, {
    cache: 'no-store',
    headers: token ? { 'X-Auth-Token': token } : {},
  })

  let res = await request(storedToken())
  if (res.status === 401) {
    const token = promptForToken()
    if (token == null) await parseError(res)
    else {
      res = await request(token)
      if (res.status === 401) {
        try { localStorage.removeItem(TOKEN_KEY) } catch { /* ignore */ }
      }
    }
  }
  if (!res.ok) await parseError(res)

  const blob = await res.blob()
  const name = fileNameFromDisposition(res.headers.get('Content-Disposition') || '', fallbackName)
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = name
  document.body.appendChild(a)
  a.click()
  a.remove()
  setTimeout(() => URL.revokeObjectURL(url), 5000)
  return name
}

export const get = <T>(path: string) => api<T>(path)
export const post = <T>(path: string, body?: unknown) =>
  api<T>(path, { method: 'POST', body: body === undefined ? undefined : JSON.stringify(body) })
/** multipart 文件上传：FormData 由浏览器设 boundary，仍走 token/401 重试。 */
export const upload = <T>(path: string, formData: FormData) =>
  api<T>(path, { method: 'POST', body: formData })
export const put = <T>(path: string, body?: unknown) =>
  api<T>(path, { method: 'PUT', body: JSON.stringify(body) })
export const del = <T>(path: string) => api<T>(path, { method: 'DELETE' })
