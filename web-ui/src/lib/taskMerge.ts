export interface MagnetInfo {
  id: number
  magnetUrl: string
  fileSize: string | null
  fileSizeBytes: number
}

export interface VideoWithMagnets {
  videoId: number
  code: string
  title: string
  actors: string[]
  coverImage: string | null
  magnets: MagnetInfo[]
  hasLocalFile: boolean
  site?: number | null
}

function magnetBytes(m: MagnetInfo): number {
  return Number.isFinite(m.fileSizeBytes) ? m.fileSizeBytes : 0
}

/** 同一 AV 的磁力按 URL 取并集，并按文件大小降序重排。 */
export function mergeMagnetLists(lists: MagnetInfo[][]): MagnetInfo[] {
  const byUrl = new Map<string, MagnetInfo>()
  for (const list of lists) {
    for (const m of list ?? []) {
      if (!m?.magnetUrl) continue
      const old = byUrl.get(m.magnetUrl)
      if (!old || magnetBytes(m) > magnetBytes(old)) byUrl.set(m.magnetUrl, m)
    }
  }
  return [...byUrl.values()].sort((a, b) =>
    magnetBytes(b) - magnetBytes(a) ||
    (b.fileSize ?? '').localeCompare(a.fileSize ?? '') ||
    a.id - b.id)
}

/**
 * 合并多个任务的视频列表：
 * - 按规范化番号去重；番号为空时才按 videoId 兜底；
 * - 同名 AV 的磁力取并集并重新排序；
 * - AV 顺序按首次出现保留，后并入任务的新番号追加在后。
 */
export function mergeTaskVideoLists(lists: VideoWithMagnets[][]): VideoWithMagnets[] {
  const byKey = new Map<string, VideoWithMagnets>()
  const order: string[] = []
  for (const list of lists) {
    for (const v of list ?? []) {
      const code = (v.code ?? '').trim().toUpperCase()
      const key = code ? `code:${code}` : `id:${v.videoId}`
      const old = byKey.get(key)
      if (!old) {
        byKey.set(key, { ...v, code: code || v.code, magnets: mergeMagnetLists([v.magnets ?? []]) })
        order.push(key)
        continue
      }
      old.magnets = mergeMagnetLists([old.magnets, v.magnets ?? []])
      old.hasLocalFile = old.hasLocalFile || v.hasLocalFile
      if (!old.title && v.title) old.title = v.title
      if (!old.coverImage && v.coverImage) old.coverImage = v.coverImage
      if ((!old.actors || old.actors.length === 0) && v.actors?.length) old.actors = v.actors
    }
  }
  return order.map((key) => byKey.get(key)).filter((v): v is VideoWithMagnets => !!v)
}
