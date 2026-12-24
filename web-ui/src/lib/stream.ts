import { avplayerOrigin } from './avplayer'

/** Streaming URL for a scanner id (AvPlayer 3100 /stream/{id}). */
export function streamUrl(id: number): string {
  return `${avplayerOrigin()}/stream/${id}`
}

export interface ResolvedStreamInfo {
  id: number
  name?: string
  filename?: string
}

/** Resolve a local file path to its AvPlayer scanner id + display name. */
export async function resolveStreamInfo(path: string): Promise<ResolvedStreamInfo> {
  const res = await fetch(`${avplayerOrigin()}/api/videos/resolve?path=${encodeURIComponent(path)}`, { cache: 'no-store' })
  if (!res.ok) {
    let message = `HTTP ${res.status}`
    try {
      const data = await res.json()
      if (data && typeof data.error === 'string') message = data.error
    } catch {
      /* non-JSON error body */
    }
    throw new Error(message)
  }
  const data = await res.json()
  return data as ResolvedStreamInfo
}

/** Resolve a local file path to its AvPlayer scanner id. */
export async function resolveStreamId(path: string): Promise<number> {
  const info = await resolveStreamInfo(path)
  return info.id
}
