import { post } from '../api/client'

export interface MonitorSyncDeviceResult { ok?: boolean; channel?: number; error?: string; model?: string; currentHost?: number }
export interface MonitorSyncResult {
  enabled?: boolean
  ok?: boolean
  mouse?: MonitorSyncDeviceResult | null
  keyboard?: MonitorSyncDeviceResult | null
}
export interface MonitorSyncPlan {
  mouseModel?: string
  keyboardModel?: string
  mouseChannel: number
  keyboardChannel: number
}
export interface MonitorSwitchResponse {
  ok: boolean
  input?: string
  label?: string
  code?: number
  error?: string
  simulated?: boolean
  sync?: MonitorSyncResult | null
  syncPlan?: MonitorSyncPlan | null
}

/**
 * 切换显示器输入源并执行鼠标/键盘同步：
 * 1) 调 server `/api/monitor/input`（server 端执行显示器切换，并尝试切换连接在 server 本机的 HID 设备）；
 * 2) 若 server 端同步未成功且返回了 syncPlan，则在 client 桌面端调本机服务 `/api/hidpp/switch`（设备此时连接在客户端上）。
 */
export async function switchMonitorInput(source: string): Promise<MonitorSwitchResponse> {
  const res = await post<MonitorSwitchResponse>('/api/monitor/input', { source })
  const plan = res.syncPlan
  if (res.ok && plan && (plan.mouseChannel > 0 || plan.keyboardChannel > 0) && !(res.sync && res.sync.ok === true)) {
    try {
      const local = await post<{ ok?: boolean; mouse?: MonitorSyncDeviceResult | null; keyboard?: MonitorSyncDeviceResult | null }>(
        '/api/hidpp/switch',
        {
          mouseModel: plan.mouseModel || 'mx_master_3',
          keyboardModel: plan.keyboardModel || 'mx_keys',
          mouseChannel: plan.mouseChannel,
          keyboardChannel: plan.keyboardChannel,
        },
      )
      if (local && (local.mouse || local.keyboard)) {
        res.sync = { enabled: true, ok: local.ok === true, mouse: local.mouse ?? null, keyboard: local.keyboard ?? null }
      }
    } catch {
      /* 普通浏览器/server 模式下无本机 HID 服务，保留 server 端结果 */
    }
  }
  return res
}
