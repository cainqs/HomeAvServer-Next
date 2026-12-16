/**
 * AvPlayer 流媒体服务（端口 3100）与 Web 管理端（端口 3200）同主机部署。
 * 生产环境（由 3200 托管）按当前主机名 + 3100 推断；开发环境由 VITE_AVPLAYER_ORIGIN 指定。
 */
export function avplayerOrigin(): string {
  const configured = import.meta.env.VITE_AVPLAYER_ORIGIN as string | undefined
  if (configured) return configured.replace(/\/+$/, '')
  return `${location.protocol}//${location.hostname}:3100`
}
