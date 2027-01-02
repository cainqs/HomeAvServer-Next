import { useEffect, useState } from 'react'
import { Check, HardDrive, Minus, Plus, Save, Send, Settings, X } from 'lucide-react'
import { get, post, put } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Select } from '../components/ui/select'
import { Textarea } from '../components/ui/textarea'
import { PasswordInput } from '../components/ui/password-input'
import { FolderPicker } from '../components/FolderPicker'
import { getDesktopNative, type DesktopConfig, type DesktopConfigUpdate, type HomeAvNative } from '../lib/desktop'
import { refreshFileControlEnabled } from '../lib/fileControl'

interface CrawlerConfig {
  fetchMode?: string
  flareSolverrUrl?: string
  javLibrarySteps?: string[]
  javBusSteps?: string[]
  magnetSearchConcurrency: number
  magnetSearchDelayMs: number
}

interface ConfigSnapshot {
  database: { host: string; port: number; username: string; password: string; database: string }
  redis: { host: string; password: string }
  bark: { url: string; key: string; defaultKey: string; keys: Record<string, string> | null; externalAccess?: boolean; port?: number }
  jellyfin: {
    enabled: boolean
    host: string
    port: number
    username: string
    password: string
    libraryName: string
    directories: string[]
  }
  schedule: { crawlEnabled: boolean; crawlHours: number[] }
  crawler: CrawlerConfig
  everything: { mode?: string; baseUrl: string; targetDrives: string[]; targetFolders: string[] }
  proxy: { url: string; token: string; groupName: string }
  auth: { token: string }
  ports: { avPlayer: number; management: number; portal: number; jellyfin: number; d115: number }
  ignore: { prefixes: string[] }
  wol: { broadcast: string; port: number }
  power: {
    enabled: boolean
    name: string
    macAddress: string
    broadcast: string
    wolPort: number
    checkHost: string
    checkPort: number
    shutdownSshTarget: string
    shutdownSshPort: number
    shutdownCommand: string
    rebootCommand: string
    sshKeyPath: string
    autoWakeOnSync: boolean
  }
  fileControl?: { enabled: boolean }
  smallModel?: { enabled: boolean; url: string; model: string }
  inputSync?: {
    enabled: boolean
    mouseModel: string
    keyboardModel: string
    mappings: Record<string, { mouseChannel: number; keyboardChannel: number }>
  }
}

interface DriveRow {
  letter: string
  mountPath: string
}

interface DrivesConfigResponse {
  drives?: { letter?: string; mountPath?: string; folders?: string[]; mountPathExists?: boolean }[]
  conventionalFolders?: string[]
  configFile?: string
}

interface LocalFilesConfig {
  indexMode: string
  everythingBaseUrl: string
  fileControlEnabled?: boolean
  configFile?: string
  configDir?: string
  dataDir?: string
  serverUrl?: string
  scanFolders?: string[]
}

interface JavLibraryExtensionInfo {
  available: boolean
  extensionName: string
  sessionEndpoint: string
  serverUrl: string
  steps: string[]
}

interface JavLibrarySessionInfo {
  ok: boolean
  hasCookie: boolean
  hasUserAgent: boolean
  cookieLength: number
  userAgentLength: number
  updatedAt: string
  expiresAt: string
  source: string
  ttlSeconds?: number | null
  needsRefresh: boolean
}

const FALLBACK_CONVENTIONAL_FOLDERS = [
  'Keep',
  'Fin',
  'Renamed',
  'RemoveFolder',
  'NeedToMerge',
  'OkToUpload',
  'NotFound',
  'Temp',
  'VR',
  'US',
  'Uncensored',
  'Download',
]

function deriveDriveLetter(mountPath: string): string {
  const trimmed = mountPath.trim().replace(/[\\/]+$/, '').replace(/:$/, '')
  if (!trimmed) return ''
  const parts = trimmed.split(/[\\/]+/).filter(Boolean)
  const last = parts.length > 0 ? parts[parts.length - 1] : trimmed
  return last.length === 1 ? last.toUpperCase() : last
}

const DEFAULT_FETCH_STEPS = ['direct', 'fail', 'fail']
const FETCH_STEP_VALUES = new Set(['direct', 'flaresolverr', 'fail'])

function normalizeFetchSteps(steps?: string[]): string[] {
  if (!steps || steps.length === 0) return [...DEFAULT_FETCH_STEPS]
  return [0, 1, 2].map((i) => (steps[i] && FETCH_STEP_VALUES.has(steps[i]) ? steps[i] : 'fail'))
}

function FetchStepsRow({ title, steps, onChange }: { title: string; steps: string[]; onChange: (steps: string[]) => void }) {
  return (
    <div>
      <div className="mb-2 text-sm font-medium">{title}</div>
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
        {[0, 1, 2].map((idx) => (
          <Field key={idx} label={`优先级 ${idx + 1}`}>
            <Select
              value={steps[idx] || 'fail'}
              onChange={(e) => {
                const next = [...steps]
                next[idx] = e.target.value
                onChange(next)
              }}
            >
              <option value="direct">直连</option>
              <option value="flaresolverr">FlareSolverr</option>
              <option value="fail">失败</option>
            </Select>
          </Field>
        ))}
      </div>
    </div>
  )
}

function lines(v: string): string[] {
  return v
    .split(/\r?\n/)
    .map((s) => s.trim())
    .filter(Boolean)
}

function Field({ label, hint, children }: { label: string; hint?: string; children: React.ReactNode }) {
  return (
    <div className="space-y-1">
      <label className="block text-xs font-medium text-[var(--text-muted)]">{label}</label>
      {children}
      {hint && <p className="text-xs text-[var(--text-muted)]">{hint}</p>}
    </div>
  )
}

function CheckField({ label, checked, onChange }: { label: string; checked: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="flex cursor-pointer select-none items-center gap-2 text-sm">
      <input type="checkbox" className="accent-[var(--accent)]" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      {label}
    </label>
  )
}

export function ConfigPage() {
  const [cfg, setCfg] = useState<ConfigSnapshot | null>(null)
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [notice, setNotice] = useState('')
  const [error, setError] = useState('')
  const [barkTestTitle, setBarkTestTitle] = useState('HomeAvServer 测试')
  const [barkTestBody, setBarkTestBody] = useState('这是一条来自配置中心的测试推送')
  const [barkTestResult, setBarkTestResult] = useState('')
  const [barkKeyRows, setBarkKeyRows] = useState<{ name: string; value: string }[]>([])
  const [jellyDirsText, setJellyDirsText] = useState('')
  const [evDrivesText, setEvDrivesText] = useState('')
  const [evFoldersText, setEvFoldersText] = useState('')
  const [ignoreText, setIgnoreText] = useState('')
  // 显示器配置文件（server 端 config/monitor-config.json）
  const [monitorConfigText, setMonitorConfigText] = useState('')
  const [monitorConfigFile, setMonitorConfigFile] = useState('')
  const [monitorConfigSaving, setMonitorConfigSaving] = useState(false)
  const [monitorConfigMsg, setMonitorConfigMsg] = useState('')
  const [monitorConfigError, setMonitorConfigError] = useState('')
  const [inputSyncSaving, setInputSyncSaving] = useState(false)
  const [inputSyncMsg, setInputSyncMsg] = useState('')
  const [inputSyncError, setInputSyncError] = useState('')
  const [hoursText, setHoursText] = useState('')
  const [searchMode, setSearchMode] = useState<'builtin' | 'everything'>('builtin')
  // ── 驱动器与文件夹（由原「驱动器」页并入配置中心）──
  const [driveRows, setDriveRows] = useState<DriveRow[]>([])
  const [conventionalFolders, setConventionalFolders] = useState<string[]>(FALLBACK_CONVENTIONAL_FOLDERS)
  const [drivesConfigFile, setDrivesConfigFile] = useState('')
  const [drivesSaving, setDrivesSaving] = useState(false)
  const [drivesMsg, setDrivesMsg] = useState('')
  const [drivesError, setDrivesError] = useState('')
  const [addingFolder, setAddingFolder] = useState(false)
  const [newFolderName, setNewFolderName] = useState('')
  const [foldersSaving, setFoldersSaving] = useState(false)
  // ── 客户端本机文件索引（仅桌面客户端 client 模式可用；独立于服务器）──
  const [localFiles, setLocalFiles] = useState<LocalFilesConfig | null>(null)
  const [localFilesSaving, setLocalFilesSaving] = useState(false)
  const [localFilesMsg, setLocalFilesMsg] = useState('')
  const [localFilesError, setLocalFilesError] = useState('')
  // ── JavLibrary 本地 Chrome 会话同步（server 端）──
  const [jvExtInfo, setJvExtInfo] = useState<JavLibraryExtensionInfo | null>(null)
  const [jvSession, setJvSession] = useState<JavLibrarySessionInfo | null>(null)
  const [jvExtBusy, setJvExtBusy] = useState('')
  const [jvExtMsg, setJvExtMsg] = useState('')
  const [jvExtError, setJvExtError] = useState('')
  // ── 桌面 WebView 壳（原生桥）──
  const [native] = useState<HomeAvNative | null>(() => getDesktopNative())
  const [desktopCfg, setDesktopCfg] = useState<DesktopConfig | null>(null)
  const [desktopBusy, setDesktopBusy] = useState('')
  const [desktopMsg, setDesktopMsg] = useState('')
  const [desktopError, setDesktopError] = useState('')

  async function load() {
    setLoading(true)
    setError('')
    try {
      const snap = await get<ConfigSnapshot>('/api/config')
      snap.fileControl = { enabled: snap.fileControl?.enabled === true }
      snap.bark = {
        ...snap.bark,
        externalAccess: snap.bark?.externalAccess === true,
        port: snap.bark?.port && snap.bark.port > 0 ? snap.bark.port : 9096,
      }
      snap.smallModel = {
        enabled: snap.smallModel?.enabled === true,
        url: snap.smallModel?.url ?? 'http://127.0.0.1:11434/api/chat',
        model: snap.smallModel?.model || 'avsub:qwen2.5-14b',
      }
      snap.inputSync = {
        enabled: snap.inputSync?.enabled === true,
        mouseModel: snap.inputSync?.mouseModel || 'mx_master_3',
        keyboardModel: snap.inputSync?.keyboardModel || 'mx_keys',
        mappings: snap.inputSync?.mappings ?? {},
      }
      snap.power = {
        enabled: snap.power?.enabled === true,
        name: snap.power?.name || 'Windows 主机',
        macAddress: snap.power?.macAddress ?? '',
        broadcast: snap.power?.broadcast ?? '',
        wolPort: snap.power?.wolPort ?? 0,
        checkHost: snap.power?.checkHost ?? '',
        checkPort: snap.power?.checkPort ?? 445,
        shutdownSshTarget: snap.power?.shutdownSshTarget ?? '',
        shutdownSshPort: snap.power?.shutdownSshPort ?? 22,
        shutdownCommand: snap.power?.shutdownCommand || 'shutdown /s /f /t 5',
        rebootCommand: snap.power?.rebootCommand || 'shutdown /r /t 5',
        sshKeyPath: snap.power?.sshKeyPath ?? '',
        autoWakeOnSync: snap.power?.autoWakeOnSync === true,
      }
      setCfg(snap)
      const keys = snap.bark?.keys ?? {}
      setBarkKeyRows(Object.entries(keys).map(([name, value]) => ({ name, value })))
      setJellyDirsText((snap.jellyfin?.directories ?? []).join('\n'))
      setEvDrivesText((snap.everything?.targetDrives ?? []).join(', '))
      setEvFoldersText((snap.everything?.targetFolders ?? []).join(', '))
      setSearchMode(snap.everything?.mode === 'everything' || (!snap.everything?.mode && !!snap.everything?.baseUrl) ? 'everything' : 'builtin')
      if (snap.crawler) {
        snap.crawler.flareSolverrUrl = snap.crawler.flareSolverrUrl ?? ''
        snap.crawler.javLibrarySteps = normalizeFetchSteps(snap.crawler.javLibrarySteps)
        snap.crawler.javBusSteps = normalizeFetchSteps(snap.crawler.javBusSteps)
      }
      setIgnoreText((snap.ignore?.prefixes ?? []).join('\n'))
      try {
        const mc = await get<{ configFile?: string; config?: unknown }>('/api/monitor/config')
        setMonitorConfigFile(mc.configFile ?? '')
        setMonitorConfigText(JSON.stringify(mc.config ?? {}, null, 2))
      } catch { /* 显示器配置读取失败不影响其它配置 */ }
      setHoursText((snap.schedule?.crawlHours ?? []).join(','))
      const dr = await get<DrivesConfigResponse>('/api/drives-config').catch(() => null)
      if (dr) {
        setDriveRows((dr.drives ?? []).map((d) => ({ letter: d.letter ?? '', mountPath: d.mountPath ?? '' })))
        if (dr.conventionalFolders) setConventionalFolders(dr.conventionalFolders)
        setDrivesConfigFile(dr.configFile ?? '')
      }
      if (native) {
        try {
          setDesktopCfg(await native.getConfig())
          const info = await native.getLocalService().catch(() => null)
          if (info?.ok) {
            const lc = await get<LocalFilesConfig>('/api/client-files/config').catch(() => null)
            if (lc) setLocalFiles({ ...lc, fileControlEnabled: lc.fileControlEnabled !== false })
          }
        } catch (e) {
          setDesktopError((e as Error).message)
        }
      }
      try {
        const [extInfo, sessionInfo] = await Promise.all([
          get<JavLibraryExtensionInfo>('/api/javlibrary/extension/info'),
          get<JavLibrarySessionInfo>('/api/javlibrary/session'),
        ])
        setJvExtInfo(extInfo)
        setJvSession(sessionInfo)
      } catch {
        // 扩展接口不可用不影响其他配置项
      }
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  useEffect(() => {
    load()
  }, [])

  function patch<K extends keyof ConfigSnapshot>(section: K, value: Partial<ConfigSnapshot[K]>) {
    setCfg((prev) => (prev ? { ...prev, [section]: { ...prev[section], ...value } } : prev))
  }

  function patchCrawler(value: Partial<CrawlerConfig>) {
    setCfg((prev) => (prev ? { ...prev, crawler: { ...prev.crawler, ...value } } : prev))
  }

  async function refreshJavLibrarySession() {
    setJvExtBusy('status')
    setJvExtError('')
    try {
      setJvSession(await get<JavLibrarySessionInfo>('/api/javlibrary/session'))
    } catch (e) {
      setJvExtError((e as Error).message)
    } finally {
      setJvExtBusy('')
    }
  }

  async function prepareJavLibraryExtension() {
    setJvExtBusy('prepare')
    setJvExtMsg('')
    setJvExtError('')
    try {
      const res = await post<{ ok: boolean; path?: string; serverUrl?: string; error?: string }>('/api/javlibrary/extension/prepare')
      if (res.ok) setJvExtMsg(`已解压到服务端数据目录：${res.path}`)
      else setJvExtError(res.error || '准备扩展目录失败')
    } catch (e) {
      setJvExtError((e as Error).message)
    } finally {
      setJvExtBusy('')
    }
  }

  async function addDrive() {
    setDrivesMsg('')
    setDrivesError('')
    const native = getDesktopNative()
    if (native && typeof native.pickFolder === 'function') {
      try {
        const res = await native.pickFolder({ title: '选择驱动器或文件夹' })
        if (!res?.ok || !res.path) {
          if (res?.error) setDrivesError(res.error)
          return
        }
        const mountPath = res.path.trim()
        if (driveRows.some((r) => r.mountPath.trim().toLowerCase() === mountPath.toLowerCase())) {
          setDrivesMsg(`驱动器已存在：${mountPath}`)
          return
        }
        const nextRows = [...driveRows, { letter: deriveDriveLetter(mountPath), mountPath }]
        setDriveRows(nextRows)
        await saveDrives(true, nextRows)
      } catch (e) {
        setDrivesError((e as Error).message)
      }
      return
    }
    setDriveRows((prev) => [...prev, { letter: '', mountPath: '' }])
  }

  function removeDrive(index: number) {
    setDriveRows((prev) => prev.filter((_, i) => i !== index))
    setDrivesMsg('')
    setDrivesError('')
  }

  function patchDrive(index: number, patch: Partial<DriveRow>) {
    setDriveRows((prev) =>
      prev.map((row, i) => {
        if (i !== index) return row
        const next = { ...row, ...patch }
        if (patch.mountPath !== undefined) {
          const prevDerived = deriveDriveLetter(row.mountPath)
          if (!row.letter.trim() || row.letter.trim() === prevDerived) {
            next.letter = deriveDriveLetter(patch.mountPath)
          }
        }
        return next
      }),
    )
    setDrivesMsg('')
    setDrivesError('')
  }

  async function saveDrives(showMessage = true, rowsOverride?: DriveRow[]) {
    setDrivesSaving(true)
    setDrivesError('')
    if (showMessage) setDrivesMsg('')
    try {
      const sourceRows = rowsOverride ?? driveRows
      const cleaned = sourceRows
        .map((r) => ({
          letter: (r.letter.trim() || deriveDriveLetter(r.mountPath)).trim(),
          mountPath: r.mountPath.trim(),
        }))
        .filter((r) => r.mountPath.length > 0)
      const res = await put<{ message?: string; count?: number }>('/api/drives-config', { drives: cleaned })
      setDriveRows(cleaned)
      if (showMessage) setDrivesMsg(res?.message || '驱动器配置已保存，后台重扫中…')
    } catch (e) {
      setDrivesError((e as Error).message)
      throw e
    } finally {
      setDrivesSaving(false)
    }
  }

  async function updateConventionalFolders(next: string[]): Promise<boolean> {
    setFoldersSaving(true)
    setDrivesError('')
    setDrivesMsg('')
    try {
      const res = await put<{ ok: boolean; conventionalFolders?: string[] }>('/api/drives-config/folders', { folders: next })
      setConventionalFolders(res.conventionalFolders ?? next)
      setDrivesMsg('约定文件夹已更新，后台重扫中…')
      return true
    } catch (e) {
      setDrivesError((e as Error).message)
      return false
    } finally {
      setFoldersSaving(false)
    }
  }

  async function addConventionalFolder() {
    const name = newFolderName.trim()
    if (!name) return
    if (name.includes('/') || name.includes('\\')) {
      setDrivesError('文件夹名不能包含路径分隔符')
      return
    }
    if (conventionalFolders.some((f) => f.toLowerCase() === name.toLowerCase())) {
      setDrivesError(`文件夹「${name}」已存在`)
      return
    }
    const ok = await updateConventionalFolders([...conventionalFolders, name])
    if (ok) setNewFolderName('')
  }

  async function removeConventionalFolder(name: string) {
    await updateConventionalFolders(conventionalFolders.filter((f) => f !== name))
  }

  async function save(fileControlOverride?: boolean) {
    if (!cfg) return
    setSaving(true)
    setError('')
    setNotice('')
    try {
      const keys: Record<string, string> = {}
      for (const row of barkKeyRows) {
        if (row.name.trim() && row.value.trim()) keys[row.name.trim()] = row.value.trim()
      }
      const unifiedPort = Number(cfg.ports.portal) || 3000
      const barkPort = Number(cfg.bark.port) > 0 ? Number(cfg.bark.port) : 9096
      let barkUrl = cfg.bark.url ?? ''
      if (/^https?:\/\/(127\.0\.0\.1|localhost)(:\d+)?\/?$/i.test(barkUrl.trim())) {
        barkUrl = `http://127.0.0.1:${barkPort}`
      }
      const payload: ConfigSnapshot = {
        ...cfg,
        ports: { ...cfg.ports, portal: unifiedPort, management: unifiedPort, avPlayer: unifiedPort },
        bark: {
          ...cfg.bark,
          url: barkUrl,
          externalAccess: cfg.bark.externalAccess === true,
          port: barkPort,
          keys,
        },
        jellyfin: { ...cfg.jellyfin, directories: lines(jellyDirsText) },
        crawler: { ...cfg.crawler },
        everything: {
          ...cfg.everything,
          mode: searchMode,
          targetDrives: evDrivesText.split(',').map((s) => s.trim()).filter(Boolean),
          targetFolders: evFoldersText.split(',').map((s) => s.trim()).filter(Boolean),
        },
        ignore: { prefixes: lines(ignoreText) },
        fileControl: { enabled: fileControlOverride ?? (cfg.fileControl?.enabled === true) },
        smallModel: {
          enabled: cfg.smallModel?.enabled === true,
          url: (cfg.smallModel?.url ?? '').trim(),
          model: (cfg.smallModel?.model ?? '').trim() || 'avsub:qwen2.5-14b',
        },
        inputSync: {
          enabled: cfg.inputSync?.enabled === true,
          mouseModel: cfg.inputSync?.mouseModel || 'mx_master_3',
          keyboardModel: cfg.inputSync?.keyboardModel || 'mx_keys',
          mappings: cfg.inputSync?.mappings ?? {},
        },
        schedule: {
          ...cfg.schedule,
          crawlHours: hoursText
            .split(',')
            .map((s) => Number(s.trim()))
            .filter((n) => Number.isInteger(n) && n >= 0 && n < 24),
        },
      }
      await put('/api/config', payload)
      await saveDrives(false)
      if (localFiles) await saveLocalFiles()
      setCfg(payload)
      void refreshFileControlEnabled(true)
      setNotice('已保存（含驱动器列表）。端口 / 监听地址等改动需要重启服务后生效；其余配置多数热生效。')
      const dr = await get<DrivesConfigResponse>('/api/drives-config').catch(() => null)
      if (dr) {
        setDriveRows((dr.drives ?? []).map((d) => ({ letter: d.letter ?? '', mountPath: d.mountPath ?? '' })))
        if (dr.conventionalFolders) setConventionalFolders(dr.conventionalFolders)
        setDrivesConfigFile(dr.configFile ?? '')
      }
      if (native) {
        try {
          setDesktopCfg(await native.getConfig())
        } catch (e) {
          setDesktopError((e as Error).message)
        }
      }
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSaving(false)
    }
  }

  async function saveLocalFiles() {
    if (!localFiles) return
    setLocalFilesSaving(true)
    setLocalFilesError('')
    setLocalFilesMsg('')
    try {
      const res = await put<{ ok?: boolean; indexMode?: string; everythingBaseUrl?: string; fileControlEnabled?: boolean; configFile?: string; message?: string }>(
        '/api/client-files/config',
        {
          indexMode: localFiles.indexMode,
          everythingBaseUrl: localFiles.everythingBaseUrl,
          fileControlEnabled: localFiles.fileControlEnabled !== false,
        },
      )
      setLocalFiles((prev) =>
        prev
          ? {
              ...prev,
              indexMode: res.indexMode ?? prev.indexMode,
              everythingBaseUrl: res.everythingBaseUrl ?? prev.everythingBaseUrl,
              fileControlEnabled: res.fileControlEnabled ?? prev.fileControlEnabled,
              configFile: res.configFile ?? prev.configFile,
            }
          : prev,
      )
      void refreshFileControlEnabled(true)
      setLocalFilesMsg(res.message || '已保存本机文件设置')
    } catch (e) {
      setLocalFilesError((e as Error).message)
    } finally {
      setLocalFilesSaving(false)
    }
  }

  async function saveLocalFileControl(checked: boolean) {
    if (!localFiles) return
    setLocalFiles((prev) => (prev ? { ...prev, fileControlEnabled: checked } : prev))
    setLocalFilesMsg('')
    setLocalFilesError('')
    try {
      const res = await put<{ fileControlEnabled?: boolean; configFile?: string; message?: string }>(
        '/api/client-files/config',
        {
          indexMode: localFiles.indexMode,
          everythingBaseUrl: localFiles.everythingBaseUrl,
          fileControlEnabled: checked,
        },
      )
      setLocalFiles((prev) =>
        prev ? { ...prev, fileControlEnabled: res.fileControlEnabled ?? checked, configFile: res.configFile ?? prev.configFile } : prev,
      )
      await refreshFileControlEnabled(true)
      setLocalFilesMsg(checked ? '已开启客户端文件控制功能' : '已关闭客户端文件控制功能（修改文件类入口已隐藏）')
    } catch (e) {
      setLocalFilesError((e as Error).message)
      setLocalFiles((prev) => (prev ? { ...prev, fileControlEnabled: !checked } : prev))
    }
  }

  async function testBark() {
    setBarkTestResult('发送中…')
    try {
      const res = await post<{ ok: boolean; results?: { target: string; ok: boolean; error?: string }[] }>('/api/bark/send', {
        title: barkTestTitle,
        body: barkTestBody,
      })
      setBarkTestResult(
        res.ok
          ? `发送成功：${(res.results ?? []).map((r) => r.target).join(', ')}`
          : `失败：${(res.results ?? []).map((r) => `${r.target}: ${r.error ?? '未知错误'}`).join('; ') || '未配置'}`,
      )
    } catch (e) {
      setBarkTestResult(`失败：${(e as Error).message}`)
    }
  }

  function patchDesktop(patch: Partial<DesktopConfig>) {
    setDesktopCfg((prev) => (prev ? { ...prev, ...patch } : prev))
  }

  function desktopUpdateFromState(cfg: DesktopConfig): DesktopConfigUpdate {
    return {
      mode: cfg.mode,
      serverUrl: cfg.serverUrl,
      portalPort: Number(cfg.portalPort) || 3000,
      closeBehavior: cfg.closeBehavior,
      startMinimized: cfg.startMinimized,
      autoStartServer: cfg.autoStartServer,
      stopServiceOnExit: cfg.stopServiceOnExit,
    }
  }

  async function saveDesktop(apply = false) {
    if (!native || !desktopCfg) return
    setDesktopBusy(apply ? 'apply' : 'save')
    setDesktopError('')
    setDesktopMsg('')
    try {
      let res = await native.saveConfig(desktopUpdateFromState(desktopCfg))
      setDesktopCfg(res)
      if (apply) {
        setDesktopMsg('已保存桌面设置，正在应用/重连…')
        res = await native.reconnect()
        setDesktopCfg(res)
        setDesktopMsg(res.serviceReachable ? '桌面设置已应用，服务在线。' : `桌面设置已应用${res.lastError ? '：' + res.lastError : ''}`)
      } else {
        setDesktopMsg('桌面设置已保存。关闭行为立即生效；运行模式/端口变更请点击「保存并应用/重连」或重启本机服务。')
      }
    } catch (e) {
      setDesktopError((e as Error).message)
    } finally {
      setDesktopBusy('')
    }
  }

  async function desktopAction(kind: 'start' | 'stop' | 'restart') {
    if (!native) return
    setDesktopBusy(kind)
    setDesktopError('')
    setDesktopMsg('')
    try {
      const res =
        kind === 'start'
          ? await native.startService()
          : kind === 'stop'
            ? await native.stopService()
            : await native.restartService()
      setDesktopCfg(res)
      if (kind === 'stop') setDesktopMsg('已停止由桌面壳拉起的本机服务。')
      else if (res.serviceReachable) setDesktopMsg(kind === 'start' ? '本机服务已就绪。' : '本机服务已重启并在线。')
      else setDesktopMsg(`服务未就绪${res.lastError ? '：' + res.lastError : ''}`)
    } catch (e) {
      setDesktopError((e as Error).message)
    } finally {
      setDesktopBusy('')
    }
  }

  async function desktopRefreshStatus() {
    if (!native) return
    setDesktopBusy('status')
    try {
      setDesktopCfg(await native.getStatus())
    } catch (e) {
      setDesktopError((e as Error).message)
    } finally {
      setDesktopBusy('')
    }
  }

  async function saveInputSync(next: NonNullable<ConfigSnapshot['inputSync']>) {
    setCfg((prev) => (prev ? { ...prev, inputSync: next } : prev))
    setInputSyncSaving(true)
    setInputSyncError('')
    setInputSyncMsg('')
    try {
      const res = await put<{ ok?: boolean; error?: string; enabled?: boolean; mappings?: Record<string, { mouseChannel: number; keyboardChannel: number }> }>('/api/monitor/sync-config', next)
      if (res.ok === false || res.error) throw new Error(res.error || '保存失败')
      setCfg((prev) => (prev ? { ...prev, inputSync: { ...next, enabled: res.enabled ?? next.enabled, mappings: res.mappings ?? next.mappings } } : prev))
      setInputSyncMsg(next.enabled ? '鼠标/键盘同步切换已启用' : '鼠标/键盘同步切换已关闭')
    } catch (e) {
      setInputSyncError((e as Error).message)
    } finally {
      setInputSyncSaving(false)
    }
  }

  function updateInputSyncMapping(sourceKey: string, patchMap: { mouseChannel?: number; keyboardChannel?: number }) {
    const cur = cfg?.inputSync ?? { enabled: false, mouseModel: 'mx_master_3', keyboardModel: 'mx_keys', mappings: {} }
    const prev = cur.mappings[sourceKey] ?? { mouseChannel: 0, keyboardChannel: 0 }
    const next = {
      ...cur,
      mappings: {
        ...cur.mappings,
        [sourceKey]: { ...prev, ...patchMap },
      },
    }
    void saveInputSync(next)
  }

  async function saveMonitorConfig() {
    setMonitorConfigSaving(true)
    setMonitorConfigError('')
    setMonitorConfigMsg('')
    try {
      const parsed = JSON.parse(monitorConfigText)
      const res = await post<{ ok?: boolean; configFile?: string; config?: unknown; error?: string }>('/api/monitor/config', parsed)
      if (res.ok === false || res.error) throw new Error(res.error || '保存失败')
      if (res.configFile) setMonitorConfigFile(res.configFile)
      if (res.config) setMonitorConfigText(JSON.stringify(res.config, null, 2))
      setMonitorConfigMsg('显示器配置已保存，显示器切换页面与顶部快捷按钮已更新')
      window.dispatchEvent(new Event('homeav:monitor-config-changed'))
    } catch (e) {
      setMonitorConfigError(e instanceof SyntaxError ? `JSON 格式错误：${e.message}` : (e as Error).message)
    } finally {
      setMonitorConfigSaving(false)
    }
  }

  async function resetMonitorConfig() {
    setMonitorConfigSaving(true)
    setMonitorConfigError('')
    setMonitorConfigMsg('')
    try {
      const res = await post<{ ok?: boolean; configFile?: string; config?: unknown; error?: string }>('/api/monitor/config/reset', {})
      if (res.ok === false || res.error) throw new Error(res.error || '重置失败')
      if (res.configFile) setMonitorConfigFile(res.configFile)
      if (res.config) setMonitorConfigText(JSON.stringify(res.config, null, 2))
      setMonitorConfigMsg('已恢复默认 LG 32UN880 配置')
      window.dispatchEvent(new Event('homeav:monitor-config-changed'))
    } catch (e) {
      setMonitorConfigError((e as Error).message)
    } finally {
      setMonitorConfigSaving(false)
    }
  }

  function monitorParsed(): { activeProfile?: string; profiles?: { id?: string; name?: string; sources?: { key?: string; label?: string; desc?: string; enabled?: boolean }[] }[] } | null {
    try {
      const o = JSON.parse(monitorConfigText)
      return o && typeof o === 'object' ? o : null
    } catch { return null }
  }

  function setActiveMonitorProfile(id: string) {
    try {
      const o = JSON.parse(monitorConfigText)
      o.activeProfile = id
      setMonitorConfigText(JSON.stringify(o, null, 2))
    } catch { /* 先修正 JSON 后再选 */ }
  }

  if (loading) {
    return <div className="p-6 text-sm text-[var(--text-muted)]">加载配置中…</div>
  }
  if (!cfg) {
    return <div className="p-6 text-sm text-[var(--danger)]">配置加载失败：{error}</div>
  }

  const c = cfg.crawler
  const isClientMode = !!localFiles
  const monObj = monitorParsed()
  const monProfiles = monObj?.profiles ?? []
  const monActive = monObj?.activeProfile ?? ''
  const monActiveProfile = monProfiles.find((p) => (p.id ?? '') === monActive) ?? monProfiles[0]
  const monSources = (monActiveProfile?.sources ?? []).filter((s) => !!s.key)
  const inputSync = cfg.inputSync ?? { enabled: false, mouseModel: 'mx_master_3', keyboardModel: 'mx_keys', mappings: {} }
  return (
    <div className="mx-auto max-w-5xl p-6 pb-16">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold">
            <Settings size={20} /> 配置中心
          </h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            {isClientMode
              ? '当前为客户端模式：这里只展示客户端本机配置（桌面应用、驱动器与文件夹、本机文件索引等）；服务与网络、抓取与爬虫、Bark、Jellyfin、小模型等服务器端配置请在服务器端修改。'
              : '按区域集中管理服务、存储、抓取、Bark、Jellyfin、搜索索引等配置。保存后写入部署目录的 runtime-config.json，不覆盖 appsettings 模板。'}
          </p>
        </div>
        <Button onClick={() => void save()} disabled={saving}>
          <Save size={15} /> {saving ? '保存中…' : '保存全部配置'}
        </Button>
      </div>

      {error && <div className="mt-4 rounded-lg border border-[var(--danger)] p-3 text-sm text-[var(--danger)]">{error}</div>}
      {notice && (
        <div className="mt-4 flex items-center gap-2 rounded-lg border border-[var(--success)] p-3 text-sm text-[var(--success)]">
          <Check size={15} /> {notice}
        </div>
      )}

      {/* 桌面 WebView 壳 */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>桌面应用（WebView 壳）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          {!native && (
            <p className="text-xs text-[var(--text-muted)]">
              当前在普通浏览器中运行。使用 HomeAV Next 桌面 App（WebView 壳）打开本页后，可在此配置关闭行为（彻底退出 / 最小化到托盘）、运行模式（本机服务 / 连接外部服务器）、桌面壳端口，并启停由 App 拉起的本机服务。
            </p>
          )}
          {native && desktopCfg && (
            <>
              <div className="flex flex-wrap items-center gap-3 text-xs text-[var(--text-muted)]">
                <span>平台：<b className="text-[var(--text)]">{desktopCfg.platform}</b></span>
                <span>
                  本机服务：
                  <b className={desktopCfg.serviceReachable ? 'text-[var(--success)]' : 'text-[var(--danger)]'}>
                    {desktopCfg.serviceReachable ? '在线' : desktopCfg.serviceRunning ? '进程运行中（未就绪）' : '未运行'}
                  </b>
                </span>
                {desktopCfg.pid ? <span>PID：{desktopCfg.pid}</span> : null}
                <span>入口：<code className="rounded bg-[var(--bg-hover)] px-1">{desktopCfg.portalUrl || '(未配置)'}</code></span>
                <Button variant="outline" size="sm" onClick={desktopRefreshStatus} disabled={desktopBusy === 'status'}>
                  刷新状态
                </Button>
              </div>
              {desktopCfg.lastError && <p className="text-xs text-[var(--danger)]">{desktopCfg.lastError}</p>}
              {!desktopCfg.launcherPath && (
                <p className="text-xs text-[var(--warning,#f59e0b)]">
                  未找到 HomeAvServerLauncher：请把它放到桌面 App 同目录（或 launcher 子目录），或设置环境变量 HOMEAV_LAUNCHER；否则无法从 App 启动本机服务。
                </p>
              )}
              <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
                <Field label="运行模式" hint="server = 本机运行服务（App 拉起启动器/引擎）；client = 只连接外部服务器">
                  <Select value={desktopCfg.mode} onChange={(e) => patchDesktop({ mode: e.target.value })}>
                    <option value="server">本机运行服务（server）</option>
                    <option value="client">连接外部服务器（client）</option>
                  </Select>
                </Field>
                <Field label="外部服务器地址（client 模式）" hint="例如 http://<server-ip>:3000">
                  <Input
                    value={desktopCfg.serverUrl}
                    disabled={desktopCfg.mode !== 'client'}
                    onChange={(e) => patchDesktop({ serverUrl: e.target.value })}
                  />
                </Field>
                <Field label="关闭窗口行为" hint="到托盘/菜单栏时服务继续运行；彻底退出时按下方开关决定是否停止本机服务">
                  <Select value={desktopCfg.closeBehavior} onChange={(e) => patchDesktop({ closeBehavior: e.target.value })}>
                    <option value="tray">最小化到托盘 / 菜单栏</option>
                    <option value="exit">彻底退出应用</option>
                  </Select>
                </Field>
                <Field label="应用端口（门户 + 管理 API + AvPlayer 共用）">
                  <Input type="number" value={desktopCfg.portalPort} onChange={(e) => patchDesktop({ portalPort: Number(e.target.value) })} />
                </Field>
              </div>
              <div className="flex flex-wrap gap-4">
                <CheckField label="启动时最小化到托盘 / 菜单栏" checked={desktopCfg.startMinimized} onChange={(v) => patchDesktop({ startMinimized: v })} />
                <CheckField label="打开 App 时自动启动本机服务" checked={desktopCfg.autoStartServer} onChange={(v) => patchDesktop({ autoStartServer: v })} />
                <CheckField label="退出 App 时停止由 App 拉起的本机服务" checked={desktopCfg.stopServiceOnExit} onChange={(v) => patchDesktop({ stopServiceOnExit: v })} />
              </div>
              <div className="flex flex-wrap gap-2">
                <Button variant="outline" size="sm" onClick={() => saveDesktop(false)} disabled={!!desktopBusy}>
                  {desktopBusy === 'save' ? '保存中…' : '保存桌面设置'}
                </Button>
                <Button size="sm" onClick={() => saveDesktop(true)} disabled={!!desktopBusy}>
                  {desktopBusy === 'apply' ? '应用中…' : '保存并应用 / 重连'}
                </Button>
                <Button variant="outline" size="sm" onClick={() => desktopAction('start')} disabled={!!desktopBusy}>
                  {desktopBusy === 'start' ? '启动中…' : '启动本机服务'}
                </Button>
                <Button variant="outline" size="sm" onClick={() => desktopAction('stop')} disabled={!!desktopBusy}>
                  {desktopBusy === 'stop' ? '停止中…' : '停止本机服务'}
                </Button>
                <Button variant="outline" size="sm" onClick={() => desktopAction('restart')} disabled={!!desktopBusy}>
                  {desktopBusy === 'restart' ? '重启中…' : '重启本机服务'}
                </Button>
                <Button variant="outline" size="sm" onClick={() => native.openLogs()}>
                  打开日志目录
                </Button>
                <Button variant="ghost" size="sm" onClick={() => native.quit()} disabled={!!desktopBusy}>
                  退出应用
                </Button>
              </div>
              <p className="text-xs text-[var(--text-muted)]">
                数据目录：<code className="break-all">{desktopCfg.dataDir}</code>
                {desktopCfg.launcherPath ? <> · 启动器：<code className="break-all">{desktopCfg.launcherPath}</code></> : null}
              </p>
              {desktopMsg && <p className="text-xs text-[var(--success)]">{desktopMsg}</p>}
              {desktopError && <p className="text-xs text-[var(--danger)]">{desktopError}</p>}
            </>
          )}
        </CardContent>
      </Card>

      {/* 驱动器与文件夹 */}
      <Card className="mt-6">
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
          <div>
            <CardTitle>驱动器与文件夹{localFiles ? '（本机客户端）' : ''}</CardTitle>
            <p className="mt-1 text-xs text-[var(--text-muted)]">
              {localFiles
                ? '当前为桌面客户端（client 模式）：这里的驱动器与文件夹只保存在本机，与服务器端配置互不共享、不同步；配置用于全局去重、卡片库、补封面、番号播放索引等批量扫描功能。清理、重命名、选择保留、最近播放等其他功能可在各自页面直接选择任意本机文件夹，不要求在此配置；文件操作都在本机执行。'
                : '每个驱动器默认读取下方全部约定文件夹（本地扫描 / AvPlayer / 爬虫共用）；不需要逐个配置子文件夹，也不校验子文件夹是否存在。'}
            </p>
          </div>
          <Button variant="outline" size="sm" onClick={() => void addDrive()}>
            <Plus size={14} /> 添加驱动器
          </Button>
        </CardHeader>
        <CardContent className="space-y-3">
          {driveRows.length === 0 && (
            <p className="text-xs text-[var(--text-muted)]">还没有驱动器，点击右上角「添加驱动器」。</p>
          )}
          {driveRows.map((d, i) => (
            <div key={i} className="flex flex-wrap items-center gap-2 sm:flex-nowrap">
              <HardDrive size={15} className="shrink-0 text-[var(--accent)]" />
              <Input
                className="w-20 shrink-0 text-center font-semibold"
                value={d.letter}
                placeholder="盘符"
                title="盘符（留空时自动取挂载路径最后一段）"
                onChange={(e) => patchDrive(i, { letter: e.target.value })}
              />
              <FolderPicker
                className="order-last sm:order-none"
                value={d.mountPath}
                onChange={(v) => patchDrive(i, { mountPath: v })}
                placeholder={d.mountPath.startsWith('/') ? '挂载路径，如 /Volumes/G 或 ~/mnt/G' : '挂载路径，如 G:\ 或 /Volumes/G'}
              />
              <Button
                variant="ghost"
                size="sm"
                className="ml-auto sm:ml-0"
                title="移除该驱动器"
                onClick={() => removeDrive(i)}
              >
                <Minus size={15} className="text-[var(--danger)]" />
              </Button>
            </div>
          ))}
          <div className="space-y-2 rounded-lg border border-[var(--border)] p-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span className="text-xs text-[var(--text-muted)]">
                每个驱动器默认读取的约定文件夹（可增删，保存后立即刷新）
              </span>
              <Button variant="outline" size="sm" onClick={() => setAddingFolder((v) => !v)} disabled={foldersSaving}>
                <Plus size={14} /> 添加文件夹
              </Button>
            </div>
            {addingFolder && (
              <div className="flex flex-wrap items-center gap-2">
                <Input
                  autoFocus
                  className="max-w-xs"
                  value={newFolderName}
                  onChange={(e) => setNewFolderName(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229) {
                      e.preventDefault()
                      void addConventionalFolder()
                    }
                  }}
                  placeholder="输入文件夹名，如 Keep / Fin / Download"
                />
                <Button size="sm" onClick={() => void addConventionalFolder()} disabled={foldersSaving || !newFolderName.trim()}>
                  添加
                </Button>
                <Button variant="ghost" size="sm" onClick={() => { setAddingFolder(false); setNewFolderName('') }}>
                  取消
                </Button>
              </div>
            )}
            <div className="flex flex-wrap gap-3 pt-1">
              {conventionalFolders.map((f) => (
                <span
                  key={f}
                  className="relative inline-flex items-center rounded-full border border-[var(--border)] bg-[var(--bg-hover)] px-3 py-1 text-xs"
                >
                  {f}
                  <button
                    type="button"
                    title={`移除 ${f}`}
                    aria-label={`移除 ${f}`}
                    disabled={foldersSaving}
                    onClick={() => void removeConventionalFolder(f)}
                    className="absolute -right-1.5 -top-1.5 inline-flex h-4 w-4 items-center justify-center rounded-full border border-[var(--border)] bg-[var(--bg-card)] text-[var(--text-muted)] shadow hover:text-[var(--danger)] disabled:opacity-50"
                  >
                    <X size={10} />
                  </button>
                </span>
              ))}
              {conventionalFolders.length === 0 && (
                <span className="text-xs text-[var(--text-muted)]">暂无约定文件夹，点击「添加文件夹」。</span>
              )}
            </div>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="outline" size="sm" onClick={() => saveDrives(true).catch(() => {})} disabled={drivesSaving}>
              {drivesSaving ? '保存中…' : '保存驱动器'}
            </Button>
            {drivesConfigFile && (
              <span className="break-all text-xs text-[var(--text-muted)]">
                配置文件：<code className="rounded bg-[var(--bg-hover)] px-1 py-0.5">{drivesConfigFile}</code>
              </span>
            )}
          </div>
          {drivesMsg && <p className="text-xs text-[var(--success)]">{drivesMsg}</p>}
          {drivesError && <p className="text-xs text-[var(--danger)]">{drivesError}</p>}
        </CardContent>
      </Card>

      {/* 文件控制功能（server 端） */}
      {!localFiles && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>文件控制功能</CardTitle>
          <p className="mt-1 text-xs text-[var(--text-muted)]">
            控制是否在服务器端（Web 管理台与桌面 App 的 server 模式）提供会修改/移动/删除现有文件的功能：清理文件夹、批量重命名、手动重命名、选择保留、去重、删除/移动文件等。
            服务器默认关闭；关闭后对应功能入口隐藏并拒绝修改接口。补封面、番号播放等文件读取类功能不受影响。
          </p>
        </CardHeader>
        <CardContent className="space-y-2">
          <CheckField
            label="提供文件控制功能（清理、重命名、保留、去重等修改文件操作）"
            checked={cfg.fileControl?.enabled === true}
            onChange={(v) => {
              setCfg((prev) => (prev ? { ...prev, fileControl: { enabled: v } } : prev))
              setNotice('')
              setError('')
              void save(v)
            }}
          />
          <p className="text-xs text-[var(--text-muted)]">
            当前为 server 默认关闭 / 已开启由上方开关决定；桌面客户端（client 模式）由客户端自己的文件控制开关独立控制。
          </p>
        </CardContent>
      </Card>
      )}

      {/* 文件控制功能（client 端） */}
      {localFiles && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>文件控制功能（客户端）</CardTitle>
          <p className="mt-1 text-xs text-[var(--text-muted)]">
            控制是否在本机客户端 App 中提供会修改/移动/删除现有文件的功能（清理文件夹、批量重命名、手动重命名、选择保留、去重、删除/移动文件等）。
            客户端默认开启；关闭后客户端 App 上的对应入口隐藏并拒绝修改接口。补封面、番号播放等文件读取类功能不受影响。
          </p>
        </CardHeader>
        <CardContent className="space-y-2">
          <CheckField
            label="在本机客户端提供文件控制功能（清理、重命名、保留、去重等修改文件操作）"
            checked={localFiles.fileControlEnabled !== false}
            onChange={(v) => { void saveLocalFileControl(v) }}
          />
        </CardContent>
      </Card>
      )}

      {/* 客户端本机文件索引/设置 */}
      {localFiles && (
        <Card className="mt-6">
          <CardHeader>
            <CardTitle>本机文件设置（客户端）</CardTitle>
            <p className="mt-1 text-xs text-[var(--text-muted)]">
              客户端可选择「内置本机扫描」或「Everything HTTP」作为本机文件索引（用于番号播放等本机查找）；索引只覆盖上方本机配置的驱动器与约定文件夹，不会同步到服务器。
            </p>
          </CardHeader>
          <CardContent className="space-y-4">
            <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
              <Field
                label="本机索引方式"
                hint="内置扫描：由本机文件服务直接扫描本机驱动器/约定文件夹（跨平台，macOS / Windows 均可）；Everything HTTP：使用本机或局域网 Everything 的 HTTP 索引（Windows 可选）。"
              >
                <Select
                  value={localFiles.indexMode === 'everything' ? 'everything' : 'builtin'}
                  onChange={(e) => {
                    setLocalFiles((prev) => (prev ? { ...prev, indexMode: e.target.value } : prev))
                    setLocalFilesMsg('')
                    setLocalFilesError('')
                  }}
                >
                  <option value="builtin">内置本机文件扫描（跨平台，推荐）</option>
                  <option value="everything">Everything HTTP（Windows 可选）</option>
                </Select>
              </Field>
              {localFiles.indexMode === 'everything' && (
                <Field label="本机 Everything HTTP Base URL" hint="如 http://127.0.0.1:61010；查询结果仍会按上方本机驱动器/文件夹过滤">
                  <Input
                    value={localFiles.everythingBaseUrl}
                    onChange={(e) => {
                      setLocalFiles((prev) => (prev ? { ...prev, everythingBaseUrl: e.target.value } : prev))
                      setLocalFilesMsg('')
                      setLocalFilesError('')
                    }}
                  />
                </Field>
              )}
            </div>
            <div className="flex flex-wrap items-center gap-2">
              <Button variant="outline" size="sm" onClick={() => void saveLocalFiles()} disabled={localFilesSaving}>
                {localFilesSaving ? '保存中…' : '保存本机文件设置'}
              </Button>
              {localFiles.configFile && (
                <span className="break-all text-xs text-[var(--text-muted)]">
                  本机配置：<code className="rounded bg-[var(--bg-hover)] px-1 py-0.5">{localFiles.configFile}</code>
                </span>
              )}
            </div>
            {localFilesMsg && <p className="text-xs text-[var(--success)]">{localFilesMsg}</p>}
            {localFilesError && <p className="text-xs text-[var(--danger)]">{localFilesError}</p>}
          </CardContent>
        </Card>
      )}

{/* 服务与端口 */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>服务与网络</CardTitle>
        </CardHeader>
        <CardContent className="grid grid-cols-1 gap-4 md:grid-cols-3">
          <Field label="应用端口（统一门户 + 管理 API + AvPlayer /av）" hint="三者共用同一端口；修改后需重启服务">
            <Input type="number" value={cfg.ports.portal} onChange={(e) => { const v = Number(e.target.value); patch('ports', { portal: v, management: v, avPlayer: v }) }} />
          </Field>
          <Field label="Jellyfin 端口">
            <Input type="number" value={cfg.ports.jellyfin} onChange={(e) => patch('ports', { jellyfin: Number(e.target.value) })} />
          </Field>
          <Field label="访问令牌 X-Auth-Token" hint="留空 = 局域网无鉴权；启用后浏览器与 115 扩展需填同一令牌">
            <PasswordInput value={cfg.auth.token} onChange={(e) => patch('auth', { token: e.target.value })} />
          </Field>
          <Field label="监听地址" hint="监听地址（127.0.0.1 仅本机 / 0.0.0.0 局域网）在部署 appsettings.json 的 Host 中配置；端口可修改后重启生效">
            <Input disabled value="见部署 appsettings.json（Host）" />
          </Field>
        </CardContent>
      </Card>


      )}

      {/* 远程电源（Windows 主机）：统一由 PowerControlService 消费（在线状态/WOL/SSH 关机） */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>远程电源（Windows 主机）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <p className="text-xs text-[var(--text-muted)]">
            开启后可统一检测 Windows 媒体主机在线状态（TCP 探测检测地址/端口），并在仪表盘与依赖 Windows 主机的页面展示在线/离线、提供唤醒入口。
            开机由本机向局域网广播 Wake-on-LAN 魔术包；关机/重启由本机通过 SSH 在目标机执行 shutdown 命令。经 Tailscale 远程访问门户时同样可用。
          </p>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="启用远程电源">
              <Select
                value={cfg.power.enabled ? 'true' : 'false'}
                onChange={(e) => patch('power', { enabled: e.target.value === 'true' })}
              >
                <option value="true">启用</option>
                <option value="false">停用</option>
              </Select>
            </Field>
            <Field label="显示名称">
              <Input value={cfg.power.name} onChange={(e) => patch('power', { name: e.target.value })} />
            </Field>
            <Field label="MAC 地址" hint="一般填当前在用网卡的物理地址，如 00:03:EE:00:1E:D0">
              <Input value={cfg.power.macAddress} placeholder="00:03:EE:00:1E:D0" onChange={(e) => patch('power', { macAddress: e.target.value })} />
            </Field>
            <Field label="WOL 广播地址" hint="留空则沿用旧 WOL 唤醒配置（runtime-config wol.broadcast / appsettings Crawler:WolBroadcast）；一般为 192.168.x.255">
              <Input value={cfg.power.broadcast} placeholder="192.168.50.255" onChange={(e) => patch('power', { broadcast: e.target.value })} />
            </Field>
            <Field label="WOL 端口" hint="0 = 沿用旧 WOL 端口（Management:WakeOnLanPort）；开机会同时发送到该端口与标准 9/7 端口">
              <Input type="number" value={cfg.power.wolPort} onChange={(e) => patch('power', { wolPort: Number(e.target.value) })} />
            </Field>
            <Field label="在线检测地址" hint="本机 TCP 能连上该地址的端口即视为在线；留空则不启用在线检测（依赖功能不做离线拦截）">
              <Input value={cfg.power.checkHost} placeholder="192.168.50.215" onChange={(e) => patch('power', { checkHost: e.target.value })} />
            </Field>
            <Field label="在线检测端口" hint="Windows 一般用 445（SMB）或 22（SSH）">
              <Input type="number" value={cfg.power.checkPort} onChange={(e) => patch('power', { checkPort: Number(e.target.value) })} />
            </Field>
            <Field label="关机 SSH 目标" hint="~/.ssh/config 里的别名（如 win）或 user@host">
              <Input value={cfg.power.shutdownSshTarget} placeholder="win" onChange={(e) => patch('power', { shutdownSshTarget: e.target.value })} />
            </Field>
            <Field label="SSH 端口">
              <Input type="number" value={cfg.power.shutdownSshPort} onChange={(e) => patch('power', { shutdownSshPort: Number(e.target.value) })} />
            </Field>
            <Field label="关机命令" hint="在目标机上通过 SSH 执行；Windows 默认 shutdown /s /f /t 5">
              <Input value={cfg.power.shutdownCommand} onChange={(e) => patch('power', { shutdownCommand: e.target.value })} />
            </Field>
            <Field label="重启命令">
              <Input value={cfg.power.rebootCommand} onChange={(e) => patch('power', { rebootCommand: e.target.value })} />
            </Field>
            <Field label="SSH 私钥路径" hint="留空 = 使用 ssh 默认密钥 / ssh-agent / ~/.ssh/config">
              <Input value={cfg.power.sshKeyPath} placeholder="~/.ssh/id_ed25519" onChange={(e) => patch('power', { sshKeyPath: e.target.value })} />
            </Field>
            <Field
              label="定时同步自动唤醒"
              hint="默认关闭（按需开机省电）。开启后：每 2 小时定时 AV 文件索引同步发现主机离线时，自动发送 WOL 并等待上线（最多约 3 分钟）；启动扫描与手动触发不会自动唤醒"
            >
              <Select
                value={cfg.power.autoWakeOnSync ? 'true' : 'false'}
                onChange={(e) => patch('power', { autoWakeOnSync: e.target.value === 'true' })}
              >
                <option value="false">关闭（默认）</option>
                <option value="true">开启</option>
              </Select>
            </Field>
          </div>
        </CardContent>
      </Card>
      )}

      {/* 抓取 */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>抓取与爬虫</CardTitle>
        </CardHeader>
        <CardContent className="space-y-5">
          <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
            <Field label="FlareSolverr 组件地址" hint="例如 http://127.0.0.1:9099/v1 或 http://<host>:9099/v1；留空则配置了 FlareSolverr 的优先级会失败">
              <Input
                value={c.flareSolverrUrl || ''}
                placeholder="http://127.0.0.1:9099/v1"
                onChange={(e) => patchCrawler({ flareSolverrUrl: e.target.value })}
              />
            </Field>
          </div>
          <div className="space-y-4">
            <FetchStepsRow
              title="JavLibrary"
              steps={c.javLibrarySteps ?? DEFAULT_FETCH_STEPS}
              onChange={(steps) => patchCrawler({ javLibrarySteps: steps })}
            />
            <FetchStepsRow
              title="JavBus"
              steps={c.javBusSteps ?? DEFAULT_FETCH_STEPS}
              onChange={(steps) => patchCrawler({ javBusSteps: steps })}
            />
          </div>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="磁力站点" hint="当前固定使用该站点，不支持更改">
              <Select value="sukebei" disabled>
                <option value="sukebei">sukebei.nyaa.si</option>
              </Select>
            </Field>
            <Field label="磁力搜索并发">
              <Input type="number" value={c.magnetSearchConcurrency} onChange={(e) => patchCrawler({ magnetSearchConcurrency: Number(e.target.value) })} />
            </Field>
            <Field label="磁力搜索间隔（毫秒）">
              <Input type="number" value={c.magnetSearchDelayMs} onChange={(e) => patchCrawler({ magnetSearchDelayMs: Number(e.target.value) })} />
            </Field>
          </div>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="启用每日定时抓取">
              <Select
                value={cfg.schedule.crawlEnabled ? 'true' : 'false'}
                onChange={(e) => patch('schedule', { crawlEnabled: e.target.value === 'true' })}
              >
                <option value="true">启用</option>
                <option value="false">停用</option>
              </Select>
            </Field>
            <Field label="抓取小时点（北京时间，逗号分隔）">
              <Input value={hoursText} placeholder="6,18" onChange={(e) => setHoursText(e.target.value)} />
            </Field>
          </div>
          <div className="space-y-3 rounded-lg border border-[var(--border)] p-4">
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <div className="text-sm font-medium">JavLibrary 本地 Chrome 会话同步扩展</div>
                <p className="mt-1 text-xs text-[var(--text-muted)]">
                  正常 Chrome 保持 JavLibrary 会话；扩展监听 cf_clearance 变化并同步到服务端。HomeAV 直连使用同一 Cookie 和实际 UA。
                  失效时可在扩展弹窗里后台刷新，自动标签使用 active:false，不切换当前标签页。
                </p>
              </div>
              <div className="flex flex-wrap gap-2">
                <a href="/api/javlibrary/extension/zip" download>
                  <Button variant="outline" size="sm">下载扩展 ZIP</Button>
                </a>
                <Button variant="outline" size="sm" onClick={() => void prepareJavLibraryExtension()} disabled={!!jvExtBusy}>
                  {jvExtBusy === 'prepare' ? '解压中…' : '解压到服务端数据目录'}
                </Button>
                <Button variant="ghost" size="sm" onClick={() => void refreshJavLibrarySession()} disabled={!!jvExtBusy}>
                  刷新服务端状态
                </Button>
              </div>
            </div>
            {jvExtInfo && (
              <div className="rounded-md bg-[var(--bg-hover)] p-3 text-xs">
                <div>
                  扩展默认服务器地址：<code>{jvExtInfo.serverUrl}</code>
                  <span className="ml-2 text-[var(--text-muted)]">（下载/解压时按当前服务端地址写入）</span>
                </div>
                <div className="mt-2">
                  当前服务端会话：
                  <b className={jvSession?.hasCookie && !jvSession?.needsRefresh ? 'text-[var(--success)]' : 'text-[var(--danger)]'}>
                    {jvSession?.hasCookie && !jvSession?.needsRefresh ? '已同步' : '未同步或需要刷新'}
                  </b>
                  {jvSession?.updatedAt && <span className="ml-2">更新时间：{jvSession.updatedAt.replace('T', ' ').slice(0, 19)}</span>}
                  {jvSession?.expiresAt && <span className="ml-2">Cookie 到期：{jvSession.expiresAt.replace('T', ' ').slice(0, 19)}</span>}
                </div>
              </div>
            )}
            {jvExtInfo?.steps && jvExtInfo.steps.length > 0 && (
              <ol className="list-decimal space-y-1 pl-5 text-xs text-[var(--text-muted)]">
                {jvExtInfo.steps.map((s, i) => <li key={i}>{s}</li>)}
              </ol>
            )}
            {jvExtMsg && <p className="break-all text-xs text-[var(--success)]">{jvExtMsg}</p>}
            {jvExtError && <p className="text-xs text-[var(--danger)]">{jvExtError}</p>}
          </div>
        </CardContent>
      </Card>


      )}

      {/* Bark */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>Bark 推送</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <p className="text-xs text-[var(--text-muted)]">
            服务器可直接使用随安装包提供的本机 bark-server（默认 http://127.0.0.1:9096），或填 Bark 官方公共服务器 https://api.day.app，或其它自建地址。
            设备 Key 在 iPhone Bark App 中获取。
          </p>
          <div className="grid grid-cols-1 gap-4 rounded-lg border border-[var(--border)] p-4 md:grid-cols-2">
            <Field label="随包 Bark 服务" hint="开启后局域网内其他设备可通过 http://<本机局域网IP>:端口 访问 Bark；关闭则仅本机 127.0.0.1 可访问。保存后自动重启随包 Bark。">
              <Select
                value={cfg.bark.externalAccess ? 'true' : 'false'}
                onChange={(e) => patch('bark', { externalAccess: e.target.value === 'true' })}
              >
                <option value="false">关闭（仅本机访问）</option>
                <option value="true">允许局域网访问（对外提供服务）</option>
              </Select>
            </Field>
            <Field label="Bark 服务端口" hint="随包 bark-server 监听端口；如上方 Bark 服务器地址为本机地址会自动同步端口">
              <Input
                type="number"
                value={cfg.bark.port ?? 9096}
                onChange={(e) => patch('bark', { port: Number(e.target.value) })}
              />
            </Field>
          </div>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="Bark 服务器地址">
              <Input value={cfg.bark.url} placeholder="http://127.0.0.1:9096 或 https://api.day.app" onChange={(e) => patch('bark', { url: e.target.value })} />
            </Field>
            <Field label="默认发送目标名" hint="下面设备列表中的名称；未指定目标时发送到它">
              <Input value={cfg.bark.defaultKey} onChange={(e) => patch('bark', { defaultKey: e.target.value })} />
            </Field>
          </div>
          <div>
            <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
              <span className="text-xs font-medium text-[var(--text-muted)]">设备 Key 列表（名称 → device_key）</span>
              <Button variant="outline" size="sm" onClick={() => setBarkKeyRows((rows) => [...rows, { name: '', value: '' }])}>
                添加设备
              </Button>
            </div>
            <div className="space-y-2">
              {barkKeyRows.map((row, i) => (
                <div key={i} className="flex flex-wrap items-center gap-2 sm:flex-nowrap">
                  <Input
                    className="w-full sm:max-w-[200px]"
                    placeholder="名称（如 device1）"
                    value={row.name}
                    onChange={(e) =>
                      setBarkKeyRows((rows) => rows.map((r, idx) => (idx === i ? { ...r, name: e.target.value } : r)))
                    }
                  />
                  <div className="min-w-0 flex-1">
                    <PasswordInput
                      placeholder="device_key"
                      value={row.value}
                      onChange={(e) =>
                        setBarkKeyRows((rows) => rows.map((r, idx) => (idx === i ? { ...r, value: e.target.value } : r)))
                      }
                    />
                  </div>
                  <Button variant="ghost" size="sm" className="ml-auto sm:ml-0" onClick={() => setBarkKeyRows((rows) => rows.filter((_, idx) => idx !== i))}>
                    移除
                  </Button>
                </div>
              ))}
              {barkKeyRows.length === 0 && <p className="text-xs text-[var(--text-muted)]">还没有配置设备 Key</p>}
            </div>
          </div>
          <div className="grid grid-cols-1 gap-3 rounded-lg border border-[var(--border)] p-4 md:grid-cols-[1fr_1fr_auto]">
            <Field label="测试标题">
              <Input value={barkTestTitle} onChange={(e) => setBarkTestTitle(e.target.value)} />
            </Field>
            <Field label="测试内容">
              <Input value={barkTestBody} onChange={(e) => setBarkTestBody(e.target.value)} />
            </Field>
            <div className="flex items-end">
              <Button variant="outline" onClick={testBark}>
                <Send size={14} /> 测试推送
              </Button>
            </div>
            {barkTestResult && <p className="text-xs text-[var(--text-muted)] md:col-span-3">{barkTestResult}</p>}
          </div>
        </CardContent>
      </Card>


      )}

      {/* Jellyfin */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>Jellyfin 兼容服务</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="启用 Jellyfin 兼容 API">
              <Select value={cfg.jellyfin.enabled ? 'true' : 'false'} onChange={(e) => patch('jellyfin', { enabled: e.target.value === 'true' })}>
                <option value="true">启用</option>
                <option value="false">停用</option>
              </Select>
            </Field>
            <Field label="Host">
              <Input value={cfg.jellyfin.host} onChange={(e) => patch('jellyfin', { host: e.target.value })} />
            </Field>
            <Field label="Port">
              <Input type="number" value={cfg.jellyfin.port} onChange={(e) => patch('jellyfin', { port: Number(e.target.value) })} />
            </Field>
            <Field label="用户名">
              <Input value={cfg.jellyfin.username} onChange={(e) => patch('jellyfin', { username: e.target.value })} />
            </Field>
            <Field label="密码">
              <PasswordInput value={cfg.jellyfin.password} onChange={(e) => patch('jellyfin', { password: e.target.value })} />
            </Field>
            <Field label="媒体库名称">
              <Input value={cfg.jellyfin.libraryName} onChange={(e) => patch('jellyfin', { libraryName: e.target.value })} />
            </Field>
          </div>
          <Field label="对外目录白名单（每行一个，留空 = keep/fin 默认）">
            <Textarea className="h-24" value={jellyDirsText} onChange={(e) => setJellyDirsText(e.target.value)} />
          </Field>
        </CardContent>
      </Card>


      )}

      {/* 显示器切换 */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>显示器切换</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <p className="text-xs text-[var(--text-muted)]">
            显示器型号与每个输入源的行为保存在 server 端配置文件{monitorConfigFile ? '：' : ''}
            {monitorConfigFile && <code className="ml-1 rounded bg-[var(--bg-hover)] px-1 py-0.5">{monitorConfigFile}</code>}
            。默认配置为 LG 32UN880；可按自己的显示器修改 JSON：<code>profiles[].sources[]</code> 中
            <code> key</code> 为输入源标识、<code>label</code> 为显示文字、<code>enabled</code> 控制是否可用；
            <code>action.type=m1ddc</code> 时填 <code>channel</code>（默认 input-alt）与 <code>value</code>，
            或 <code>action.type=command</code> 时提供 <code>command</code>/<code>args</code> 自定义命令。
          </p>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
            <Field label="当前显示器型号（activeProfile）" hint="选择当前使用的显示器配置；修改后点击保存">
              <Select value={monActive} onChange={(e) => setActiveMonitorProfile(e.target.value)}>
                {monProfiles.length === 0 && <option value="">（JSON 解析失败或无 profiles）</option>}
                {monProfiles.map((p) => (
                  <option key={p.id ?? ''} value={p.id ?? ''}>
                    {(p.name || p.id) ?? ''}
                  </option>
                ))}
              </Select>
            </Field>
          </div>
          <Field label="显示器配置文件内容（JSON）">
            <Textarea
              className="h-80 font-mono text-xs"
              spellCheck={false}
              value={monitorConfigText}
              onChange={(e) => setMonitorConfigText(e.target.value)}
            />
          </Field>
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="outline" size="sm" onClick={() => void saveMonitorConfig()} disabled={monitorConfigSaving}>
              {monitorConfigSaving ? '保存中…' : '保存显示器配置'}
            </Button>
            <Button variant="ghost" size="sm" onClick={() => void resetMonitorConfig()} disabled={monitorConfigSaving}>
              恢复默认（LG 32UN880）
            </Button>
            {monitorConfigMsg && <span className="text-xs text-[var(--success)]">{monitorConfigMsg}</span>}
            {monitorConfigError && <span className="text-xs text-[var(--danger)]">{monitorConfigError}</span>}
          </div>
        </CardContent>
      </Card>
      )}

      {/* 鼠标/键盘同步切换（Logitech HID++） */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>鼠标/键盘同步切换（Logitech）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <p className="text-xs text-[var(--text-muted)]">
            启用后，切换显示器输入源时同时通过 Logitech HID++（Change Host）把配置的鼠标/键盘切到对应设备通道；默认关闭。
            目前仅支持鼠标 <b>Logitech MX Master 3</b>（<code>mx_master_3</code>）和键盘 <b>Logitech MX Keys</b>（<code>mx_keys</code>），
            需要 mouse/keyboard 当前连接在 server 所在 Mac 且已授予输入监控权限。
            可调用 <code>POST /api/monitor/input</code> 传 <code>{`{"source":"hdmi1","simulate":true}`}</code> 模拟显示器切换（跳过显示器命令，仅执行同步切换）；
            <code>GET/PUT /api/monitor/sync-config</code> 可读写本配置。
          </p>
          <div className="flex flex-wrap items-center gap-4">
            <CheckField
              label="启用鼠标/键盘同步切换"
              checked={inputSync.enabled}
              onChange={(v) => { void saveInputSync({ ...inputSync, enabled: v }) }}
            />
            {inputSyncSaving && <span className="text-xs text-[var(--text-muted)]">保存中…</span>}
            {inputSyncMsg && <span className="text-xs text-[var(--success)]">{inputSyncMsg}</span>}
            {inputSyncError && <span className="text-xs text-[var(--danger)]">{inputSyncError}</span>}
          </div>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
            <Field label="鼠标设备（目前仅支持）">
              <Select value={inputSync.mouseModel || 'mx_master_3'} onChange={(e) => { void saveInputSync({ ...inputSync, mouseModel: e.target.value }) }}>
                <option value="mx_master_3">Logitech MX Master 3（mx_master_3）</option>
              </Select>
            </Field>
            <Field label="键盘设备（目前仅支持）">
              <Select value={inputSync.keyboardModel || 'mx_keys'} onChange={(e) => { void saveInputSync({ ...inputSync, keyboardModel: e.target.value }) }}>
                <option value="mx_keys">Logitech MX Keys（mx_keys）</option>
              </Select>
            </Field>
          </div>
          <div className="space-y-2 rounded-lg border border-[var(--border)] p-3">
            <div className="text-xs font-medium text-[var(--text-muted)]">显示器输入源 → 鼠标/键盘设备映射（输入源动态来自当前显示器配置；设备通道 1/2/3 对应该设备的 Easy-Switch 设备1/2/3）</div>
            {monSources.length === 0 ? (
              <p className="text-xs text-[var(--warn,#f59e0b)]">当前显示器配置没有解析到输入源，请先保存上方显示器配置。</p>
            ) : (
              <div className="space-y-2">
                {monSources.map((src) => {
                  const key = src.key as string
                  const m = inputSync.mappings[key] ?? { mouseChannel: 0, keyboardChannel: 0 }
                  return (
                    <div key={key} className="grid grid-cols-1 items-center gap-2 md:grid-cols-[1fr_1fr_1fr]">
                      <div className="text-sm">
                        <span className="font-medium">{src.label || key}</span>
                        <code className="ml-1.5 rounded bg-[var(--bg-hover)] px-1 py-0.5 text-[11px] text-[var(--text-muted)]">{key}</code>
                      </div>
                      <Field label="鼠标">
                        <Select value={String(m.mouseChannel)} onChange={(e) => updateInputSyncMapping(key, { mouseChannel: Number(e.target.value) })}>
                          <option value="0">不切换</option>
                          <option value="1">设备1</option>
                          <option value="2">设备2</option>
                          <option value="3">设备3</option>
                        </Select>
                      </Field>
                      <Field label="键盘">
                        <Select value={String(m.keyboardChannel)} onChange={(e) => updateInputSyncMapping(key, { keyboardChannel: Number(e.target.value) })}>
                          <option value="0">不切换</option>
                          <option value="1">设备1</option>
                          <option value="2">设备2</option>
                          <option value="3">设备3</option>
                        </Select>
                      </Field>
                    </div>
                  )
                })}
              </div>
            )}
          </div>
        </CardContent>
      </Card>
      )}

      {/* 本地小模型（重命名兜底） */}
      {!isClientMode && (
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>本地小模型（重命名兜底）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <p className="text-xs text-[var(--text-muted)]">
            规则无法从原始文件名提取番号时，调用服务端配置的小模型分析文件名；若识别出固定噪声模式会记录到数据库
            filename_patterns，并在后续重命名中自动应用。模型端点支持 OpenAI 兼容 /v1/chat/completions 或 Ollama /api/chat。
          </p>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="启用小模型兜底">
              <Select
                value={cfg.smallModel?.enabled ? 'true' : 'false'}
                onChange={(e) => patch('smallModel', { enabled: e.target.value === 'true' })}
              >
                <option value="false">停用</option>
                <option value="true">启用</option>
              </Select>
            </Field>
            <Field label="模型 URL" hint="例如 http://127.0.0.1:11434/v1/chat/completions 或 http://<host>:11434/api/chat">
              <Input
                value={cfg.smallModel?.url ?? ''}
                placeholder="http://127.0.0.1:11434/api/chat"
                onChange={(e) => patch('smallModel', { url: e.target.value })}
              />
            </Field>
            <Field label="模型名称">
              <Input
                value={cfg.smallModel?.model ?? 'avsub:qwen2.5-14b'}
                placeholder="avsub:qwen2.5-14b"
                onChange={(e) => patch('smallModel', { model: e.target.value })}
              />
            </Field>
          </div>
        </CardContent>
      </Card>


      )}

            {/* 搜索索引 */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>搜索与文件索引</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field
              label="搜索方式"
              hint="内置文件系统搜索由服务端直接扫描「驱动器与文件夹」中的全部约定文件夹（macOS / Windows 通用，不依赖 Everything）；Everything HTTP 为 Windows 可选。"
            >
              <Select value={searchMode} onChange={(e) => setSearchMode(e.target.value === 'everything' ? 'everything' : 'builtin')}>
                <option value="builtin">内置文件系统搜索（跨平台，推荐）</option>
                <option value="everything">Everything HTTP（Windows 可选）</option>
              </Select>
            </Field>
            {searchMode === 'everything' && (
              <>
                <Field label="Everything HTTP Base URL" hint="如 http://127.0.0.1:61010">
                  <Input value={cfg.everything.baseUrl} onChange={(e) => patch('everything', { baseUrl: e.target.value })} />
                </Field>
                <Field label="目标盘符（逗号分隔）">
                  <Input value={evDrivesText} placeholder="G,H,I" onChange={(e) => setEvDrivesText(e.target.value)} />
                </Field>
                <Field label="目标文件夹约定名（逗号分隔）">
                  <Input value={evFoldersText} placeholder="Keep,Fin,Download" onChange={(e) => setEvFoldersText(e.target.value)} />
                </Field>
              </>
            )}
          </div>
          <Field label="忽略文件名前缀/模式（每行一个）">
            <Textarea className="h-24" value={ignoreText} onChange={(e) => setIgnoreText(e.target.value)} />
          </Field>
          <p className="text-xs text-[var(--text-muted)]">
            {searchMode === 'builtin'
              ? '内置搜索会扫描上方「驱动器与文件夹」中每个驱动器的全部约定俗成文件夹，无需单独配置搜索目录；子文件夹不存在会自动跳过。'
              : 'Everything 搜索只索引 Windows 上 Everything HTTP 服务的索引；请确保目标盘符/文件夹与驱动器配置一致。'}
          </p>
        </CardContent>
      </Card>

      <div className="mt-6 flex justify-end">
        <Button onClick={() => void save()} disabled={saving}>
          <Save size={15} /> {saving ? '保存中…' : '保存全部配置'}
        </Button>
      </div>
    </div>
  )
}
