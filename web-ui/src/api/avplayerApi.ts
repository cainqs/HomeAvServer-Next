import { avplayerOrigin } from '../lib/avplayer'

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

/** AvPlayer（3100）API 直连封装（CORS 已放开，跨源可调）。 */
export async function avGet<T>(path: string): Promise<T> {
  const res = await fetch(`${avplayerOrigin()}${path}`)
  if (!res.ok) await parseError(res)
  return (await res.json()) as T
}

export async function avPost<T>(path: string, body?: unknown): Promise<T> {
  const res = await fetch(`${avplayerOrigin()}${path}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!res.ok) await parseError(res)
  return (await res.json()) as T
}

export async function avPut<T>(path: string, body?: unknown): Promise<T> {
  const res = await fetch(`${avplayerOrigin()}${path}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (!res.ok) await parseError(res)
  return (await res.json()) as T
}
