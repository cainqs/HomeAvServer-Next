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
  // 合并 headers：Token 优先级最高，保证 401 重试时带上新令牌
  const buildHeaders = (extraToken?: string): HeadersInit => {
    const token = extraToken ?? storedToken()
    // multipart（FormData）时不要强制 Content-Type: application/json —— 边界由浏览器生成；
    // 否则上传接口会因为强行序列化而失败。
    const isFormData = typeof FormData !== 'undefined' && init?.body instanceof FormData
    return {
      ...(isFormData ? {} : { 'Content-Type': 'application/json' }),
      ...(token ? { 'X-Auth-Token': token } : {}),
      ...((init?.headers as Record<string, string>) ?? {}),
    }
  }

  let res = await fetch(path, { ...init, headers: buildHeaders() })

  // 401 且本机无有效令牌（或此前存的错了）：索要一次并重试
  if (res.status === 401) {
    const token = promptForToken()
    if (token != null) {
      res = await fetch(path, { ...init, headers: buildHeaders(token) })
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
  return (await res.json()) as T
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
