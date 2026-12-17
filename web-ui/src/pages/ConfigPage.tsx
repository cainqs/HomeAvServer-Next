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
  bark: { url: string; key: string; defaultKey: string; keys: Record<string, string> | null }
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
  fileControl?: { enabled: boolean }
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

  async function save() {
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
      const payload: ConfigSnapshot = {
        ...cfg,
        ports: { ...cfg.ports, portal: unifiedPort, management: unifiedPort, avPlayer: unifiedPort },
        bark: { ...cfg.bark, keys },
        jellyfin: { ...cfg.jellyfin, directories: lines(jellyDirsText) },
        crawler: { ...cfg.crawler },
        everything: {
          ...cfg.everything,
          mode: searchMode,
          targetDrives: evDrivesText.split(',').map((s) => s.trim()).filter(Boolean),
          targetFolders: evFoldersText.split(',').map((s) => s.trim()).filter(Boolean),
        },
        ignore: { prefixes: lines(ignoreText) },
        fileControl: { enabled: cfg.fileControl?.enabled === true },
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

  if (loading) {
    return <div className="p-6 text-sm text-[var(--text-muted)]">加载配置中…</div>
  }
  if (!cfg) {
    return <div className="p-6 text-sm text-[var(--danger)]">配置加载失败：{error}</div>
  }

  const c = cfg.crawler
  return (
    <div className="mx-auto max-w-5xl p-6 pb-16">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold">
            <Settings size={20} /> 配置中心
          </h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            按区域集中管理服务、存储、抓取、Bark、Jellyfin、搜索索引等配置。保存后写入部署目录的 runtime-config.json，不覆盖 appsettings 模板。
          </p>
        </div>
        <Button onClick={save} disabled={saving}>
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
            <div key={i} className="flex items-center gap-2">
              <HardDrive size={15} className="shrink-0 text-[var(--accent)]" />
              <Input
                className="w-20 shrink-0 text-center font-semibold"
                value={d.letter}
                placeholder="盘符"
                title="盘符（留空时自动取挂载路径最后一段）"
                onChange={(e) => patchDrive(i, { letter: e.target.value })}
              />
              <FolderPicker
                value={d.mountPath}
                onChange={(v) => patchDrive(i, { mountPath: v })}
                placeholder={d.mountPath.startsWith('/') ? '挂载路径，如 /Volumes/G 或 ~/mnt/G' : '挂载路径，如 G:\ 或 /Volumes/G'}
              />
              <Button
                variant="ghost"
                size="sm"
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

      {/* 文件控制功能（服务器） */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>文件控制功能{localFiles ? '（服务器）' : ''}</CardTitle>
          <p className="mt-1 text-xs text-[var(--text-muted)]">
            控制是否在服务器 Web 端提供会修改/移动/删除现有文件的功能：清理文件夹、批量重命名、手动重命名、选择保留、去重、删除/移动文件等。
            服务器默认关闭；关闭后只影响服务器 Web 端，不影响已连接的桌面客户端（客户端由自己的本机开关控制）。补封面、番号播放等文件读取类功能不受影响。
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
            }}
          />
          {localFiles && cfg.fileControl?.enabled === true && localFiles.fileControlEnabled === false && (
            <p className="text-xs text-[var(--warn,#f59e0b)]">服务器已开启文件控制，但本机客户端开关已关闭，本机客户端仍不会展示这些功能。</p>
          )}
        </CardContent>
      </Card>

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
            <div className="space-y-1 rounded-lg border border-[var(--border)] p-3">
              <CheckField
                label="在本机客户端提供文件控制功能（清理、重命名、保留、去重等修改文件操作）"
                checked={localFiles.fileControlEnabled !== false}
                onChange={(v) => {
                  setLocalFiles((prev) => (prev ? { ...prev, fileControlEnabled: v } : prev))
                  setLocalFilesMsg('')
                  setLocalFilesError('')
                }}
              />
              <p className="text-xs text-[var(--text-muted)]">
                客户端默认开启，独立于服务器开关；本机开关关闭时客户端不展示这些功能。服务器文件控制开关只影响服务器 Web 端，不影响桌面客户端。补封面、番号播放等文件读取类功能不受影响。
              </p>
            </div>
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

      {/* 抓取 */}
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
        </CardContent>
      </Card>

      {/* Bark */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>Bark 推送</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <p className="text-xs text-[var(--text-muted)]">
            服务器可直接使用随安装包提供的本机 bark-server（默认 http://127.0.0.1:9096），或填 Bark 官方公共服务器 https://api.day.app，或其它自建地址。
            设备 Key 在 iPhone Bark App 中获取。
          </p>
          <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
            <Field label="Bark 服务器地址">
              <Input value={cfg.bark.url} placeholder="http://127.0.0.1:9096 或 https://api.day.app" onChange={(e) => patch('bark', { url: e.target.value })} />
            </Field>
            <Field label="默认发送目标名" hint="下面设备列表中的名称；未指定目标时发送到它">
              <Input value={cfg.bark.defaultKey} onChange={(e) => patch('bark', { defaultKey: e.target.value })} />
            </Field>
          </div>
          <div>
            <div className="mb-2 flex items-center justify-between">
              <span className="text-xs font-medium text-[var(--text-muted)]">设备 Key 列表（名称 → device_key）</span>
              <Button variant="outline" size="sm" onClick={() => setBarkKeyRows((rows) => [...rows, { name: '', value: '' }])}>
                添加设备
              </Button>
            </div>
            <div className="space-y-2">
              {barkKeyRows.map((row, i) => (
                <div key={i} className="flex items-center gap-2">
                  <Input
                    className="max-w-[200px]"
                    placeholder="名称（如 device1）"
                    value={row.name}
                    onChange={(e) =>
                      setBarkKeyRows((rows) => rows.map((r, idx) => (idx === i ? { ...r, name: e.target.value } : r)))
                    }
                  />
                  <PasswordInput
                    placeholder="device_key"
                    value={row.value}
                    onChange={(e) =>
                      setBarkKeyRows((rows) => rows.map((r, idx) => (idx === i ? { ...r, value: e.target.value } : r)))
                    }
                  />
                  <Button variant="ghost" size="sm" onClick={() => setBarkKeyRows((rows) => rows.filter((_, idx) => idx !== i))}>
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

      {/* Jellyfin */}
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
        <Button onClick={save} disabled={saving}>
          <Save size={15} /> {saving ? '保存中…' : '保存全部配置'}
        </Button>
      </div>
    </div>
  )
}
