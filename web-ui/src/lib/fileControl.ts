import { useEffect, useState } from 'react'
import { get } from '../api/client'

export interface AppSettings {
  removeFolderSizeGB?: number
  playRecentSizeGB?: number
  fileControlEnabled?: boolean
  clientFileControlEnabled?: boolean
  serverFileControlEnabled?: boolean
  [key: string]: unknown
}

let cached: boolean | null = null
let lastAt = 0
let inflight: Promise<boolean> | null = null
const listeners = new Set<(v: boolean) => void>()

function notify(next: boolean) {
  if (cached === next) return
  cached = next
  for (const fn of listeners) fn(next)
}

/**
 * 是否提供文件控制功能（清理/重命名/保留/去重/删除/移动等修改文件操作）。
 * 统一读取 /api/settings 的 fileControlEnabled：
 *   - 服务器（Web 端）由服务器配置中心的文件控制开关决定（默认关闭）；
 *   - 桌面客户端 client 模式由本机文件服务的本机客户端开关决定（默认开启，独立于服务器开关）。
 * 文件读取类功能（补封面、番号播放等）不使用此开关。
 */
let refreshSeq = 0

export async function refreshFileControlEnabled(force = false): Promise<boolean> {
  if (!force && cached !== null && Date.now() - lastAt < 15000) return cached
  // force 时无视旧 inflight，发起新请求；用序号丢弃过期响应，避免保存后仍被旧请求覆盖
  if (!force && inflight) return inflight
  const seq = ++refreshSeq
  const p = (async () => {
    try {
      const settings = await get<AppSettings>('/api/settings')
      if (seq === refreshSeq) notify(settings.fileControlEnabled === true)
    } catch {
      // 无法确认时按关闭处理（服务器默认关闭，避免权限泄露）
      if (seq === refreshSeq) notify(false)
    } finally {
      if (seq === refreshSeq) {
        lastAt = Date.now()
        inflight = null
      }
    }
    return cached === true
  })()
  inflight = p
  return p
}

/** 订阅文件控制能力；组件挂载时立即刷新，并在窗口聚焦/可见时定时刷新以跟随配置变化。 */
export function useFileControlEnabled(): boolean {
  const [enabled, setEnabled] = useState(cached === true)
  useEffect(() => {
    const listener = (v: boolean) => setEnabled(v)
    listeners.add(listener)
    setEnabled(cached === true)
    void refreshFileControlEnabled(true)

    const onFocus = () => { void refreshFileControlEnabled(true) }
    window.addEventListener('focus', onFocus)
    const timer = window.setInterval(() => {
      if (document.visibilityState === 'visible') void refreshFileControlEnabled(true)
    }, 15000)
    return () => {
      listeners.delete(listener)
      window.removeEventListener('focus', onFocus)
      window.clearInterval(timer)
    }
  }, [])
  return enabled
}
