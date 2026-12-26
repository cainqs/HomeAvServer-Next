/** Desktop WebView shell (HomeAvDesktop) native bridge contract. */

export interface DesktopConfig {
  platform: 'macos' | 'windows' | string
  dataDir: string
  mode: 'server' | 'client' | string
  serverUrl: string
  portalPort: number
  closeBehavior: 'tray' | 'exit' | string
  startMinimized: boolean
  autoStartServer: boolean
  stopServiceOnExit: boolean
  portalUrl: string
  launcherPath: string
  serviceRunning: boolean
  ownedService: boolean
  serviceReachable: boolean
  lastError?: string
  pid?: number | null
}

export interface DesktopConfigUpdate {
  mode?: string
  serverUrl?: string
  portalPort?: number
  closeBehavior?: string
  startMinimized?: boolean
  autoStartServer?: boolean
  stopServiceOnExit?: boolean
}

export interface LocalServiceInfo {
  ok: boolean
  url?: string
  token?: string
  port?: number
  mode?: string
  error?: string
}

export interface HomeAvNative {
  isNative: true
  platform: string
  send: <T = unknown>(method: string, params?: Record<string, unknown>) => Promise<T>
  getConfig: () => Promise<DesktopConfig>
  saveConfig: (cfg: DesktopConfigUpdate) => Promise<DesktopConfig>
  getStatus: () => Promise<DesktopConfig>
  startService: () => Promise<DesktopConfig>
  stopService: () => Promise<DesktopConfig>
  restartService: () => Promise<DesktopConfig>
  reconnect: () => Promise<DesktopConfig>
  quit: () => Promise<boolean>
  openExternal: (url: string) => Promise<boolean>
  openLogs: () => Promise<string>
  reload: () => Promise<boolean>
  showWindow: () => Promise<boolean>
  minimizeWindow?: () => Promise<boolean>
  hideSpotlight?: () => Promise<boolean>
  resizeSpotlight?: (height: number) => Promise<boolean>
  playLocalPath?: (path: string) => Promise<boolean>
  playLocalPaths?: (paths: string[]) => Promise<boolean>
  prepareExtension: () => Promise<{ ok: boolean; path?: string; error?: string }>
  openChromeExtensions: () => Promise<{ ok: boolean; browser?: string; error?: string }>
  deleteFiles: (paths: string[]) => Promise<{ ok: boolean; deleted?: number; failed?: string[] }>
  openLocalPlaylist: (paths: string[]) => Promise<{ ok: boolean; error?: string }>
  getLocalService: () => Promise<LocalServiceInfo>
  pickFolder: (opts?: { title?: string; initialPath?: string }) => Promise<{ ok: boolean; path?: string; cancelled?: boolean; error?: string }>
}

export function getDesktopNative(): HomeAvNative | null {
  if (typeof window === 'undefined') return null
  const w = window as unknown as { homeAvNative?: HomeAvNative }
  const n = w.homeAvNative
  return n && n.isNative ? n : null
}
