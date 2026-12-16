/**
 * AvPlayer 流媒体服务已合并到统一 Web 应用端口的 `/av` 前缀下（门户 + 管理 API + AvPlayer 同源同端口）。
 * 开发环境可用 VITE_AVPLAYER_ORIGIN 覆盖为独立地址。
 */
export function avplayerOrigin(): string {
  const configured = import.meta.env.VITE_AVPLAYER_ORIGIN as string | undefined
  if (configured) return configured.replace(/\/+$/, '')
  return `${location.origin}/av`
}
