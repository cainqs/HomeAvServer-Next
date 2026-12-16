/** Route hotlink-protected remote covers through the server-side /api/image proxy. */
export function coverUrl(url: string | null | undefined): string {
  if (!url) return ''
  if (/^https?:\/\//i.test(url)) return `/api/image?url=${encodeURIComponent(url)}`
  return url
}
