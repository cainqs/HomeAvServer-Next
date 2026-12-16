import { coverUrl } from './cover'

/**
 * crawler（javlibrary/javbus）视频封面 URL。
 * javbus 封面走 /api/imageproxy（服务端反代 + Referer 防盗链）；
 * 其它（javlibrary 等）走 /api/image 通用反代。
 */
export function javCoverUrl(coverImage: string | null | undefined, code?: string | null): string {
  if (!coverImage) return ''
  const isBus = /javbus\.com|(^|\/)pics\//i.test(coverImage)

  if (isBus) {
    let path = coverImage
    if (/^https?:\/\//i.test(path)) {
      try {
        path = new URL(path).pathname.replace(/^\//, '')
      } catch {
        path = path.replace(/^https?:\/\/[^/]+\//, '')
      }
    } else {
      path = path.replace(/^\//, '')
    }
    return `/api/imageproxy/${path}?code=${encodeURIComponent(code ?? '')}`
  }

  return coverUrl(coverImage)
}
