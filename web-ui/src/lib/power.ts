import { useCallback, useEffect, useRef, useState } from 'react'
import { get, post } from '../api/client'

/**
 * Windows 媒体主机（远程电源目标）的统一在线状态。
 * 后端 GET /api/power/status 由 PowerControlService 提供短 TTL 缓存 + 并发去重，
 * 前端 5 秒轮询不会每次都在服务端建立新的 TCP 连接。
 */
export interface PowerStatus {
  enabled: boolean
  name: string
  macAddress: string
  broadcast: string
  wolPort: number
  checkHost: string
  checkPort: number
  online: boolean
  /** online / offline / unknown（未配置检测地址） */
  state?: 'online' | 'offline' | 'unknown'
  /** 是否启用了远程电源在线检测（Enabled 且配置了 CheckHost） */
  monitoring?: boolean
  wakeConfigured: boolean
  shutdownConfigured: boolean
  sshTarget: string
  shutdownCommand?: string
  rebootCommand?: string
  autoWakeOnSync?: boolean
  /** 最近一次 TCP 探测时间（Unix 秒） */
  lastChecked?: number
  cached?: boolean
  error?: string
}

export interface PowerOperationResult {
  ok?: boolean
  message?: string
  ports?: number[]
  online?: boolean
  waitedMs?: number
}

/** 发送 WOL 魔术包（唯一入口：/api/power/wake）。 */
export async function wakePowerHost(): Promise<PowerOperationResult> {
  return post<PowerOperationResult>('/api/power/wake', {})
}

/** 轮询远程电源状态（默认 5 秒；页面不可见时暂停）。 */
export function usePowerStatus(intervalMs = 5000) {
  const [power, setPower] = useState<PowerStatus | null>(null)
  const [powerError, setPowerError] = useState('')
  const inflightRef = useRef(false)

  const refreshPower = useCallback(async (force = false) => {
    if (inflightRef.current && !force) return
    inflightRef.current = true
    try {
      const s = await get<PowerStatus>(`/api/power/status${force ? '?refresh=1' : ''}`)
      setPower(s)
      setPowerError('')
    } catch (e) {
      // 旧版引擎无此接口时静默忽略，不影响页面其它功能
      setPowerError((e as Error).message)
    } finally {
      inflightRef.current = false
    }
  }, [])

  useEffect(() => {
    void refreshPower()
    const timer = window.setInterval(() => {
      if (!document.hidden) void refreshPower()
    }, intervalMs)
    return () => window.clearInterval(timer)
  }, [refreshPower, intervalMs])

  return { power, powerError, refreshPower, setPower }
}

/** 是否处于「已启用远程电源在线检测且当前离线」的状态。 */
export function isHostOffline(power: PowerStatus | null | undefined): boolean {
  if (!power) return false
  const monitoring = power.monitoring ?? (power.enabled && !!power.checkHost)
  return monitoring && power.online === false
}

/** 统一的离线提示文案（不含「」以外标点，便于拼接到各页面提示中）。 */
export function hostOfflineText(power: PowerStatus | null | undefined): string {
  const name = power?.name || 'Windows 主机'
  if (power?.checkHost) return `${name}当前离线（${power.checkHost}:${power.checkPort} 不可达）`
  return `${name}当前离线`
}

export function formatLastChecked(lastChecked?: number): string {
  if (!lastChecked) return ''
  try {
    return new Date(lastChecked * 1000).toLocaleTimeString()
  } catch {
    return ''
  }
}
