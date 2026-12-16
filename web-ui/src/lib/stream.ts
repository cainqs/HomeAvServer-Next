import { avplayerOrigin } from './avplayer'

/** Streaming URL for a scanner id (AvPlayer 3100 /stream/{id}). */
export function streamUrl(id: number): string {
  return `${avplayerOrigin()}/stream/${id}`
}

/** Resolve a local file path to its AvPlayer scanner id. */
export async function resolveStreamId(path: string): Promise<number> {
  const res = await fetch(`${avplayerOrigin()}/api/videos/resolve?path=${encodeURIComponent(path)}`)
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
  return data.id as number
}
