import { useCallback, useEffect, useState } from 'react'
import { Activity, Bell, Clock, Cloud, Cookie, Cpu, Database, HardDrive, MemoryStick, Power, PowerOff, RefreshCw, RotateCw, Save, Search, Send, Server, ShieldCheck, Users } from 'lucide-react'
import { get, post } from '../api/client'
import { Badge } from '../components/ui/badge'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { AvFileIndexCard } from '../components/AvFileIndexCard'
import { Input } from '../components/ui/input'
import { confirmDialog } from '../lib/confirm'
import { formatLastChecked, hostOfflineText, isHostOffline, usePowerStatus } from '../lib/power'
import { formatSize } from '../lib/utils'

interface RedisHealth {
  connected: boolean
  host?: string
  usedMemory?: number
  usedMemoryHuman?: string
  totalMemory?: number
  keyCount?: number
  version?: string
  error?: string
}

interface DbHealth {
  connected: boolean
  host?: string
  port?: number
  database?: string
  version?: string
  videoCount?: number
  error?: string
}

interface ReachableHealth {
  reachable: boolean
  url?: string
  status?: number
  error?: string
}

interface BarkHealth extends ReachableHealth {
  targets?: string[]
  defaultKey?: string
  configured?: boolean
}

interface ServiceItem {
  name: string
  url: string
}

interface JavLibrarySessionStatus {
  hasCookie: boolean
  hasUserAgent: boolean
  cookieLength: number
  userAgentLength: number
  updatedAt: string
  expiresAt: string
  source: string
  ttlSeconds?: number | null
  needsRefresh: boolean
  refreshRequested: boolean
}

interface DashboardStatus {
  timestamp?: string
  redis: RedisHealth
  db: DbHealth
  bark: BarkHealth
  javlibrary?: { steps?: string[]; session?: JavLibrarySessionStatus }
  javbus?: { steps?: string[] }
  flareSolverrUrl?: string
  flareSolverr?: { configured?: boolean; reachable?: boolean; url?: string; status?: number; error?: string }
  everything?: ReachableHealth
  services: ServiceItem[]
}

interface EverythingHit {
  name: string
  path: string
  size: number
  isFolder: boolean
}

interface Connections {
  activeConnections: number
  clients: string[]
  windowSeconds: number
}

interface AppResourcePoint {
  at: number
  cpuPercent: number
  workingSetBytes: number
}

interface AppResources {
  pid: number
  name: string
  cpuPercent: number
  cpuCores: number
  workingSetBytes: number
  peakWorkingSetBytes: number
  privateBytes: number
  managedHeapBytes: number
  memoryTotalBytes: number
  memoryPercent: number
  threads: number
  uptimeSeconds: number
  sampledAt: string
  history: AppResourcePoint[]
}

interface D115Session {
  cookie: string
  userAgent: string
  updatedAt?: number | null
}

interface MountDriveStatus {
  letter: string
  mountPath: string
  mounted: boolean
  mountPathExists: boolean
}

interface MountsStatus {
  totalCount: number
  mountedCount: number
  allMounted: boolean
  drives: MountDriveStatus[]
  recoverSupported: boolean
  recoverScript?: string
  platform?: string
}

function isLoopbackHost(host?: string): boolean {
  if (!host) return true
  const h = host.replace(/^\[|\]$/g, '').toLowerCase()
  return h === '127.0.0.1' || h === 'localhost' || h === '::1'
}

function serverDisplayHost(): string {
  return window.location.hostname || '127.0.0.1'
}

// Client 模式下后端返回的是 server 本机地址（127.0.0.1:端口）；展示时替换为当前访问的 server 主机名，
// 这样客户端只配置 server 地址，仪表盘即可看到 server 实际 host:端口。
function displayHostPort(host?: string, port?: number | string): string {
  if (!host) return ''
  let h = host.trim()
  let p = port != null ? String(port) : ''
  const m = h.match(/^(\[[^\]]+\]|[^:]+)(?::(\d+))?$/)
  if (m) {
    h = m[1]
    if (m[2] && !p) p = m[2]
  }
  if (isLoopbackHost(h)) h = serverDisplayHost()
  return p ? `${h}:${p}` : h
}

function displayUrl(url?: string): string {
  if (!url) return ''
  try {
    const u = new URL(url)
    if (isLoopbackHost(u.hostname)) {
      const host = serverDisplayHost()
      u.hostname = host.includes(':') ? `[${host}]` : host
      return u.toString().replace(/\/$/, '')
    }
    return url
  } catch {
    return url
  }
}

function StatusDot({ ok }: { ok: boolean }) {
  return (
    <span className="inline-flex h-2.5 w-2.5 shrink-0 items-center justify-center">
      <span
        className={`h-2.5 w-2.5 rounded-full ${ok ? 'bg-[var(--success)]' : 'bg-[var(--danger)]'}`}
        style={{
          boxShadow: `0 0 6px ${ok ? 'color-mix(in srgb, var(--success) 80%, transparent)' : 'color-mix(in srgb, var(--danger) 80%, transparent)'}`,
        }}
      />
    </span>
  )
}

function Row({ label, value }: { label: string; value?: React.ReactNode }) {
  if (value == null || value === '') return null
  return (
    <div className="flex items-center justify-between gap-3 text-sm">
      <span className="shrink-0 text-[var(--text-muted)]">{label}</span>
      <span className="min-w-0 break-all font-medium text-[var(--text)]">{value}</span>
    </div>
  )
}


export function DashboardPage() {
  const [status, setStatus] = useState<DashboardStatus | null>(null)
  const [connections, setConnections] = useState<Connections | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [lastUpdate, setLastUpdate] = useState('')
  const [barkMsg, setBarkMsg] = useState('')
  const [barkSending, setBarkSending] = useState(false)
  const [barkResult, setBarkResult] = useState('')
  const [barkTargets, setBarkTargets] = useState<string[]>([])
  const [evQuery, setEvQuery] = useState('')
  const [evResults, setEvResults] = useState<EverythingHit[]>([])
  const [evSearching, setEvSearching] = useState(false)
  const [evSearched, setEvSearched] = useState(false)
  const [evError, setEvError] = useState('')
  const [d115, setD115] = useState<D115Session>({ cookie: '', userAgent: '', updatedAt: null })
  const [d115Msg, setD115Msg] = useState('')
  // 统一的 Windows 媒体主机在线状态（轮询 /api/power/status，服务端有短 TTL 缓存 + 并发去重）
  const { power, refreshPower } = usePowerStatus()
  const hostOffline = isHostOffline(power)
  const [powerBusy, setPowerBusy] = useState('')
  const [powerMsg, setPowerMsg] = useState('')

  // 受管盘挂载状态（仪表盘「挂载状态」卡片）
  const [mounts, setMounts] = useState<MountsStatus | null>(null)
  const [mountsLoaded, setMountsLoaded] = useState(false)
  const [mountsBusy, setMountsBusy] = useState('')
  const [mountsMsg, setMountsMsg] = useState('')

  const loadMounts = useCallback(async () => {
    try {
      const m = await get<MountsStatus>('/api/mounts/status')
      setMounts(m)
    } catch (e) {
      setMountsMsg(`挂载检测失败：${(e as Error).message}`)
    } finally {
      setMountsLoaded(true)
    }
  }, [])

  async function recoverMounts() {
    setMountsBusy('recover')
    setMountsMsg('')
    try {
      const res = await post<{ ok?: boolean; message?: string; status?: MountsStatus }>('/api/mounts/recover', {})
      if (res?.status) setMounts(res.status)
      setMountsMsg(res?.message || (res?.ok ? '已恢复挂载' : '恢复挂载未完成'))
    } catch (e) {
      setMountsMsg(`恢复挂载失败：${(e as Error).message}`)
    } finally {
      setMountsBusy('')
    }
  }

  async function runPowerAction(kind: 'wake' | 'shutdown' | 'reboot') {
    if (kind === 'shutdown') {
      const ok = await confirmDialog('确定要关闭 Windows 主机吗？（约 5 秒后关机）', {
        title: '关闭主机', confirmText: '关机', cancelText: '取消', danger: true,
      })
      if (!ok) return
    }
    if (kind === 'reboot') {
      const ok = await confirmDialog('确定要重启 Windows 主机吗？', {
        title: '重启主机', confirmText: '重启', cancelText: '取消', danger: true,
      })
      if (!ok) return
    }
    setPowerBusy(kind)
    setPowerMsg('')
    try {
      const res = await post<{ ok?: boolean; message?: string }>(`/api/power/${kind}`, {})
      setPowerMsg(res?.message || (kind === 'wake' ? '已发送开机魔术包' : '指令已发送'))
      window.setTimeout(() => { void refreshPower(true) }, kind === 'wake' ? 5000 : 3000)
    } catch (e) {
      setPowerMsg(`操作失败：${(e as Error).message}`)
    } finally {
      setPowerBusy('')
    }
  }
  const [resources, setResources] = useState<AppResources | null>(null)

  const load = useCallback(async () => {
    setLoading(true)
    setError('')
    void loadMounts()
    try {
      const [s, c] = await Promise.all([
        get<DashboardStatus>('/api/dashboard/status'),
        get<Connections>('/api/dashboard/connections'),
      ])
      setStatus(s)
      setConnections(c)
      setLastUpdate(new Date().toLocaleTimeString())
      // Bark 发送目标：默认选中 defaultKey（device1）；切换刷新时保留仍然有效的已选目标
      const availableTargets = s.bark?.targets ?? []
      const defaultTarget = s.bark?.defaultKey || availableTargets[0] || ''
      setBarkTargets((prev) => {
        const stillValid = prev.filter((t) => availableTargets.includes(t))
        if (stillValid.length > 0) return stillValid
        return defaultTarget ? [defaultTarget] : []
      })
      // 115 会话独立拉取：接口不可用不拖垮整个仪表盘
      try {
        const d = await get<D115Session>('/api/d115/session')
        setD115({ cookie: d?.cookie ?? '', userAgent: d?.userAgent ?? '', updatedAt: d?.updatedAt ?? null })
      } catch {
        setD115({ cookie: '', userAgent: '', updatedAt: null })
      }
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [loadMounts])

  useEffect(() => {
    load()
  }, [load])

  // 当前应用（引擎进程）资源占用：独立轻量接口，每 3 秒轮询；页面不可见时暂停。
  useEffect(() => {
    let disposed = false
    async function poll() {
      if (document.hidden) return
      try {
        const r = await get<AppResources>('/api/dashboard/resources')
        if (!disposed) setResources(r)
      } catch {
        /* 保留上一次数据，等下个周期重试 */
      }
    }
    poll()
    const timer = window.setInterval(poll, 3000)
    const onVisible = () => { if (!document.hidden) poll() }
    document.addEventListener('visibilitychange', onVisible)
    return () => {
      disposed = true
      window.clearInterval(timer)
      document.removeEventListener('visibilitychange', onVisible)
    }
  }, [])

  function toggleBarkTarget(name: string) {
    setBarkTargets((prev) => (prev.includes(name) ? prev.filter((t) => t !== name) : [...prev, name]))
  }

  function toggleAllBarkTargets() {
    const all = status?.bark?.targets ?? []
    const defaultTarget = status?.bark?.defaultKey || all[0] || ''
    setBarkTargets((prev) => (prev.length >= all.length && all.length > 0 ? (defaultTarget ? [defaultTarget] : []) : [...all]))
  }

  async function sendBark() {
    const body = barkMsg.trim()
    if (!body) return
    const available = status?.bark?.targets ?? []
    const targets = available.length > 0 ? barkTargets.filter((t) => available.includes(t)) : []
    if (available.length > 0 && targets.length === 0) {
      setBarkResult('请先选择发送目标')
      return
    }
    setBarkSending(true)
    setBarkResult('')
    try {
      const res = await post<{
        success?: boolean
        results?: { target: string; ok: boolean; error?: string }[]
      }>('/api/dashboard/bark-send', targets.length > 0 ? { body, targets } : { body })
      const results = res?.results ?? []
      const failed = results.filter((r) => !r.ok)
      if (failed.length > 0) {
        const okNames = results.filter((r) => r.ok).map((r) => r.target)
        const failText = failed.map((r) => `${r.target}（${r.error ?? '失败'}）`).join('、')
        setBarkResult(`${okNames.length > 0 ? `已发送：${okNames.join('、')}；` : ''}失败：${failText}`)
      } else {
        setBarkResult(`已发送：${(results.length > 0 ? results.map((r) => r.target) : targets).join('、') || '默认目标'}`)
      }
      setBarkMsg('')
    } catch (e) {
      setBarkResult(`发送失败：${(e as Error).message}`)
    } finally {
      setBarkSending(false)
    }
  }

  async function searchEverything() {
    const q = evQuery.trim()
    if (!q) return
    setEvSearching(true)
    setEvError('')
    try {
      const res = await get<EverythingHit[]>(
        `/api/dashboard/everything-search?query=${encodeURIComponent(q)}&limit=100`,
      )
      setEvResults(res ?? [])
      setEvSearched(true)
    } catch (e) {
      setEvError((e as Error).message)
    } finally {
      setEvSearching(false)
    }
  }

  async function saveD115() {
    setD115Msg('')
    try {
      const r = await post<{ ok: boolean; msg?: string }>('/api/d115/session', {
        cookie: d115.cookie,
        userAgent: d115.userAgent,
      })
      setD115Msg(r?.ok ? '已保存' : (r?.msg ?? '保存失败'))
      if (r?.ok) await load()
    } catch (e) {
      setD115Msg(`保存失败：${(e as Error).message}`)
    }
  }

  async function clearD115() {
    setD115Msg('')
    try {
      const r = await post<{ ok: boolean; msg?: string }>('/api/d115/session', { cookie: '', userAgent: '' })
      setD115Msg(r?.ok ? '已清空' : (r?.msg ?? '清空失败'))
      if (r?.ok) await load()
    } catch (e) {
      setD115Msg(`清空失败：${(e as Error).message}`)
    }
  }

  return (
    <div className="p-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-semibold">仪表盘</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">各组件连接情况与在线用户</p>
        </div>
        <Button variant="outline" onClick={() => { void load(); void refreshPower(true); void loadMounts() }} disabled={loading}>
          <RefreshCw size={15} className={loading ? 'animate-spin' : ''} />
          刷新{lastUpdate ? ` · ${lastUpdate}` : ''}
        </Button>
      </div>

      {error && <p className="mt-4 text-sm text-[var(--danger)]">{error}</p>}

      {/* Windows 媒体主机离线提示：依赖它的本地索引同步 / 115 云下载本地状态 / 本地文件搜索等会受限 */}
      {hostOffline && power && (
        <div className="mt-4 flex flex-wrap items-center justify-between gap-3 rounded-lg border border-[color-mix(in_srgb,var(--warn)_35%,transparent)] bg-[color-mix(in_srgb,var(--warn)_10%,transparent)] px-4 py-3 text-sm">
          <div className="min-w-0">
            <span className="font-medium text-[var(--warn)]">{hostOfflineText(power)}</span>
            <span className="ml-2 text-xs text-[var(--text-muted)]">
              本地文件索引同步、115 云下载本地状态、补封面与本地文件搜索等依赖 Windows 主机的功能在主机离线时会快速跳过或提示。
              {power.lastChecked ? `最近检测 ${formatLastChecked(power.lastChecked)}` : ''}
            </span>
          </div>
          <div className="flex shrink-0 items-center gap-2">
            {power.wakeConfigured && (
              <Button size="md" onClick={() => void runPowerAction('wake')} disabled={!!powerBusy}>
                <Power size={14} /> {powerBusy === 'wake' ? '发送中…' : '唤醒（WOL）'}
              </Button>
            )}
            <Button variant="outline" size="md" onClick={() => void refreshPower(true)} disabled={!!powerBusy}>
              <RefreshCw size={14} /> 重新检测
            </Button>
          </div>
        </div>
      )}
      {powerMsg && hostOffline && <p className="mt-2 text-xs text-[var(--text-muted)]">{powerMsg}</p>}

      {!status && loading && (
        <div className="mt-8 text-sm text-[var(--text-muted)]">加载中...</div>
      )}

      {resources && <AppResourceCard data={resources} />}
      <AvFileIndexCard />

      {status && (
        <>
          {/* 组件健康状态 */}
          <div className="mt-6 grid grid-cols-1 gap-4 sm:grid-cols-2 xl:grid-cols-4">
            <Card>
              <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
                <CardTitle className="flex items-center gap-2">
                  <Database size={16} /> Redis
                </CardTitle>
                <StatusDot ok={status.redis.connected} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row label="地址" value={displayHostPort(status.redis.host)} />
                <Row label="状态" value={status.redis.connected ? '已连接' : '断开'} />
                <Row
                  label="内存使用"
                  value={
                    status.redis.usedMemoryHuman
                      ? `${status.redis.usedMemoryHuman}${status.redis.totalMemory ? ` / ${formatSize(status.redis.totalMemory)}` : ''}`
                      : status.redis.usedMemory
                        ? formatSize(status.redis.usedMemory)
                        : undefined
                  }
                />
                <Row label="键数量" value={status.redis.keyCount} />
                <Row label="版本" value={status.redis.version} />
                {status.redis.error && <p className="text-xs text-[var(--danger)]">{status.redis.error}</p>}
              </CardContent>
            </Card>

            <Card>
              <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
                <CardTitle className="flex items-center gap-2">
                  <Server size={16} /> PostgreSQL
                </CardTitle>
                <StatusDot ok={status.db.connected} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row label="地址" value={displayHostPort(status.db.host, status.db.port)} />
                <Row label="数据库" value={status.db.database} />
                <Row label="状态" value={status.db.connected ? '已连接' : '断开'} />
                <Row label="影片数" value={status.db.videoCount?.toLocaleString()} />
                <Row label="版本" value={status.db.version} />
                {status.db.error && <p className="text-xs text-[var(--danger)]">{status.db.error}</p>}
              </CardContent>
            </Card>

            <Card>
              <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
                <CardTitle className="flex items-center gap-2">
                  <Bell size={16} /> Bark 推送
                </CardTitle>
                <StatusDot ok={status.bark.reachable} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row label="地址" value={displayUrl(status.bark.url)} />
                <Row label="状态" value={status.bark.reachable ? '可达' : '不可达'} />
                {status.bark.error && <p className="text-xs text-[var(--danger)]">{status.bark.error}</p>}
                {(status.bark.targets?.length ?? 0) > 0 && (
                  <div className="mt-2">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-xs text-[var(--text-muted)]">发送给（单选 / 多选）</span>
                      <button
                        type="button"
                        className="text-xs text-sky-400 hover:text-sky-300 hover:underline"
                        onClick={toggleAllBarkTargets}
                      >
                        {barkTargets.length >= (status.bark.targets?.length ?? 0) ? '仅默认' : '全选'}
                      </button>
                    </div>
                    <div className="mt-1 flex flex-wrap gap-1.5">
                      {(status.bark.targets ?? []).map((t) => {
                        const on = barkTargets.includes(t)
                        const isDefault = t === (status.bark.defaultKey ?? '')
                        return (
                          <button
                            key={t}
                            type="button"
                            onClick={() => toggleBarkTarget(t)}
                            title={isDefault ? '默认发送目标' : t}
                            className={`inline-flex items-center gap-1 rounded-full border px-2.5 py-1 text-xs font-medium transition ${
                              on
                                ? 'border-[var(--accent)] bg-[var(--accent)] text-white'
                                : 'border-[var(--border)] text-[var(--text-muted)] hover:bg-[var(--bg-hover)]'
                            }`}
                          >
                            {on && '✓ '}
                            {t}
                            {isDefault && <span className="opacity-70">·默认</span>}
                          </button>
                        )
                      })}
                    </div>
                  </div>
                )}
                <div className="mt-3 flex gap-2">
                  <Input
                    value={barkMsg}
                    onChange={(e) => setBarkMsg(e.target.value)}
                    onKeyDown={(e) => { if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229) sendBark() }}
                    placeholder="输入要发送的消息…"
                  />
                  <Button
                    size="md"
                    onClick={sendBark}
                    disabled={
                      barkSending ||
                      !barkMsg.trim() ||
                      ((status.bark.targets?.length ?? 0) > 0 && barkTargets.length === 0)
                    }
                  >
                    <Send size={14} />
                    {barkSending ? '发送中…' : '发送'}
                  </Button>
                </div>
                {barkResult && <p className="text-xs text-[var(--text-muted)]">{barkResult}</p>}
              </CardContent>
            </Card>

            <Card>
              <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
                <CardTitle className="flex items-center gap-2">
                  <ShieldCheck size={16} /> 抓取方式
                </CardTitle>
                <StatusDot ok={!!status.flareSolverr?.reachable} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row
                  label="FlareSolverr"
                  value={!status.flareSolverr?.configured ? '未配置' : status.flareSolverr.reachable ? `可达${status.flareSolverr.status ? ` (HTTP ${status.flareSolverr.status})` : ''}` : '不可达'}
                />
                <Row label="地址" value={displayUrl(status.flareSolverr?.url)} />
                {status.flareSolverr?.error && <p className="text-xs text-[var(--danger)]">{status.flareSolverr.error}</p>}
              </CardContent>
            </Card>
          </div>

          {/* JavLibrary Cookie：正常 Chrome 扩展同步到 Redis 的 cf_clearance + UA 状态 */}
          <Card className="mt-4">
            <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
              <CardTitle className="flex items-center gap-2">
                <Cookie size={16} /> JavLibrary Cookie
              </CardTitle>
              <div className="flex items-center gap-2">
                <span className="text-xs text-[var(--text-muted)]">
                  {(() => {
                    const s = status.javlibrary?.session
                    if (s?.hasCookie && !s.needsRefresh) return '可用'
                    if (s?.refreshRequested) return '已失效，等待扩展刷新'
                    if (s?.hasCookie) return '需要刷新'
                    return '未同步'
                  })()}
                </span>
                <StatusDot ok={!!status.javlibrary?.session?.hasCookie && !status.javlibrary?.session?.needsRefresh} />
              </div>
            </CardHeader>
            <CardContent className="space-y-1.5">
              {(() => {
                const s = status.javlibrary?.session
                const ok = !!s?.hasCookie && !s?.needsRefresh
                return (
                  <>
                    <Row label="状态" value={ok ? '可用（HomeAV 可直接复用）' : s?.refreshRequested ? '服务端已请求扩展刷新' : s?.hasCookie ? 'Cookie 已过期或缺少 User-Agent' : '未同步或已过期'} />
                    <Row label="上次同步" value={s?.updatedAt ? new Date(s.updatedAt).toLocaleString() : undefined} />
                    <Row label="Cookie 到期" value={s?.expiresAt ? new Date(s.expiresAt).toLocaleString() : undefined} />
                    <Row label="来源" value={s?.source || undefined} />
                    <Row label="会话内容" value={s?.hasCookie ? `Cookie ${s.cookieLength} 字符 · UA ${s.userAgentLength} 字符` : undefined} />
                    {!ok && (
                      <p className="pt-1 text-xs text-[var(--text-muted)]">
                        {s?.refreshRequested
                          ? 'JavLibrary 直连最近收到 403/挑战，已清除旧会话；本地 Chrome 扩展下次检查时会后台刷新，不会切换当前标签。'
                          : '当前没有可用会话。请在配置中心「抓取与爬虫」下载并安装 JavLibrary 本地 Chrome 会话扩展。'}
                      </p>
                    )}
                    {ok && (
                      <p className="pt-1 text-xs text-[var(--text-muted)]">
                        扩展只同步 Cookie 与真实 UA；请保持 Chrome 与 HomeAV 使用同一出口节点。
                      </p>
                    )}
                  </>
                )
              })()}
            </CardContent>
          </Card>

          {/* 远程电源：Windows 主机在线状态 + WOL 开机 / SSH 关机（统一状态中心 PowerControlService） */}
          {power?.enabled && (
            <Card className="mt-4">
              <CardHeader className="flex flex-row items-center justify-between">
                <CardTitle className="flex items-center gap-2">
                  <Power size={16} /> {power.name || 'Windows 主机'} 电源
                </CardTitle>
                <div className="flex items-center gap-2">
                  <span className="text-xs text-[var(--text-muted)]">
                    {power.state === 'unknown' || !power.checkHost ? '未配置检测' : power.online ? '在线' : '离线'}
                    {power.lastChecked ? ` · 最近检测 ${formatLastChecked(power.lastChecked)}` : ''}
                    {power.cached ? '（缓存）' : ''}
                  </span>
                  <StatusDot ok={power.online} />
                </div>
              </CardHeader>
              <CardContent className="space-y-3">
                <div className="space-y-1.5">
                  <Row label="检测地址" value={power.checkHost ? `${power.checkHost}:${power.checkPort}` : undefined} />
                  <Row label="MAC" value={power.macAddress || undefined} />
                  <Row label="广播地址" value={power.broadcast ? `${power.broadcast}:${power.wolPort}` : undefined} />
                  <Row label="关机方式" value={power.shutdownConfigured ? `SSH ${power.sshTarget}` : undefined} />
                  <Row label="定时同步自动唤醒" value={power.autoWakeOnSync ? '已开启' : '关闭（按需开机）'} />
                </div>
                <div className="flex flex-wrap items-center gap-2">
                  <Button size="md" onClick={() => void runPowerAction('wake')} disabled={!!powerBusy || !power.wakeConfigured || power.online}>
                    <Power size={14} /> {powerBusy === 'wake' ? '发送中…' : '开机（WOL）'}
                  </Button>
                  <Button size="md" variant="outline" onClick={() => void runPowerAction('shutdown')} disabled={!!powerBusy || !power.shutdownConfigured || !power.online}>
                    <PowerOff size={14} /> {powerBusy === 'shutdown' ? '执行中…' : '关机'}
                  </Button>
                  <Button size="md" variant="outline" onClick={() => void runPowerAction('reboot')} disabled={!!powerBusy || !power.shutdownConfigured || !power.online}>
                    <RotateCw size={14} /> {powerBusy === 'reboot' ? '执行中…' : '重启'}
                  </Button>
                  <Button size="md" variant="outline" onClick={() => void refreshPower(true)} disabled={!!powerBusy}>
                    <RefreshCw size={14} /> 立即检测
                  </Button>
                </div>
                {powerMsg && <p className="text-xs text-[var(--text-muted)]">{powerMsg}</p>}
                {power.error && <p className="text-xs text-[var(--text-muted)]">{power.error}</p>}
                {!power.wakeConfigured && <p className="text-xs text-[var(--text-muted)]">尚未配置 MAC 地址 / 广播地址（配置中心 → 服务与网络 → 远程电源）。</p>}
                {!power.shutdownConfigured && <p className="text-xs text-[var(--text-muted)]">尚未配置关机 SSH 目标（配置中心 → 服务与网络 → 远程电源）。</p>}
              </CardContent>
            </Card>
          )}

          {/* 挂载状态：受管盘（drives-config.json）挂载点检测 + 一键恢复挂载 */}
          <Card className="mt-4">
            <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
              <CardTitle className="flex items-center gap-2">
                <HardDrive size={16} /> 挂载状态
              </CardTitle>
              <div className="flex items-center gap-2">
                <span className="text-xs text-[var(--text-muted)]">
                  {mounts
                    ? mounts.totalCount === 0
                      ? '未配置受管盘'
                      : `已挂载 ${mounts.mountedCount}/${mounts.totalCount}`
                    : mountsLoaded ? '检测失败' : '检测中…'}
                </span>
                {mounts && mounts.totalCount > 0 && <StatusDot ok={mounts.allMounted} />}
              </div>
            </CardHeader>
            <CardContent className="space-y-3">
              {mounts && mounts.drives.length > 0 && (
                <div className="grid grid-cols-2 gap-2 sm:grid-cols-3 lg:grid-cols-5">
                  {mounts.drives.map((d) => (
                    <div
                      key={d.mountPath}
                      title={d.mountPath}
                      className={`flex items-center gap-2 rounded-md border px-2.5 py-1.5 text-xs ${
                        d.mounted
                          ? 'border-[var(--border)] bg-[var(--bg)]'
                          : 'border-[color-mix(in_srgb,var(--danger)_40%,transparent)] bg-[color-mix(in_srgb,var(--danger)_8%,transparent)]'
                      }`}
                    >
                      <StatusDot ok={d.mounted} />
                      <span className="font-semibold">{d.letter}</span>
                      <span className="min-w-0 truncate text-[var(--text-muted)]">
                        {d.mounted ? '已挂载' : d.mountPathExists ? '未挂载' : '路径不存在'}
                      </span>
                    </div>
                  ))}
                </div>
              )}
              {mounts && mounts.totalCount === 0 && (
                <p className="text-xs text-[var(--text-muted)]">drives-config.json 中还没有配置驱动器。</p>
              )}
              <div className="flex flex-wrap items-center gap-2">
                <Button
                  size="md"
                  onClick={() => void recoverMounts()}
                  disabled={!!mountsBusy || !mounts?.recoverSupported}
                  title={mounts?.recoverSupported ? `执行 ${mounts.recoverScript || 'mount-smb.sh'} 恢复挂载` : '当前平台不支持一键恢复挂载'}
                >
                  <HardDrive size={14} /> {mountsBusy === 'recover' ? '恢复中…' : '恢复挂载'}
                </Button>
                <Button variant="outline" size="md" onClick={() => void loadMounts()} disabled={!!mountsBusy}>
                  <RefreshCw size={14} /> 重新检测
                </Button>
              </div>
              {mountsMsg && <p className="text-xs text-[var(--text-muted)]">{mountsMsg}</p>}
              {mounts && !mounts.recoverSupported && mounts.platform === 'macos' && (
                <p className="text-xs text-[var(--text-muted)]">未找到挂载脚本 scripts/mount-smb.sh，无法从仪表盘一键恢复。</p>
              )}
              {mounts && mounts.recoverSupported && (
                <p className="text-xs text-[var(--text-muted)]">恢复挂载会重新执行挂载看门狗（{mounts.recoverScript || 'scripts/mount-smb.sh'}），把未挂载的盘重新挂到固定路径。</p>
              )}
            </CardContent>
          </Card>

          {/* 115 登录会话（共享缓存：WinForms 面板与这里都会读写） */}
          <Card className="mt-4">
            <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
              <CardTitle className="flex items-center gap-2">
                <Cloud size={16} /> 115 会话
              </CardTitle>
              <StatusDot ok={!!d115.cookie} />
            </CardHeader>
            <CardContent className="space-y-3">
              <Row
                label="上次获取"
                value={
                  d115.updatedAt
                    ? new Date(d115.updatedAt * 1000).toLocaleString()
                    : undefined
                }
              />
              {!d115.cookie && (
                <p className="text-xs text-[var(--text-muted)]">
                  当前为空：未获取或已过期。（推荐在「115 网盘」页安装 Chrome 扩展自动上传；也可手动填写下方保存。）
                </p>
              )}
              <div className="space-y-1">
                <label className="text-xs text-[var(--text-muted)]">
                  Cookie（name=value; ...）
                </label>
                <textarea
                  value={d115.cookie}
                  onChange={(e) => setD115({ ...d115, cookie: e.target.value })}
                  rows={4}
                  spellCheck={false}
                  className="w-full rounded-md border border-[var(--border)] bg-[var(--bg)] p-2 font-mono text-xs text-[var(--text)] outline-none focus:border-[var(--accent)]"
                  placeholder="空 = 未获取 / 已过期"
                />
              </div>
              <div className="space-y-1">
                <label className="text-xs text-[var(--text-muted)]">User-Agent</label>
                <Input
                  value={d115.userAgent}
                  onChange={(e) => setD115({ ...d115, userAgent: e.target.value })}
                  placeholder="空 = 未获取"
                />
              </div>
              <div className="flex items-center gap-2">
                <Button size="md" onClick={saveD115}>
                  <Save size={14} /> 保存
                </Button>
                <Button size="md" variant="outline" onClick={clearD115}>
                  清空
                </Button>
                {d115Msg && <span className="text-xs text-[var(--text-muted)]">{d115Msg}</span>}
              </div>
            </CardContent>
          </Card>

          {/* Everything 搜索 */}
          <Card className="mt-4">
            <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
              <CardTitle className="flex items-center gap-2">
                <Search size={16} /> 文件搜索
              </CardTitle>
              <StatusDot ok={status.everything?.reachable ?? false} />
            </CardHeader>
            <CardContent className="space-y-3">
              <Row label="地址" value={status.everything?.url} />
              {hostOffline && (
                <p className="flex flex-wrap items-center gap-2 text-xs text-[var(--warn)]">
                  <span>{hostOfflineText(power)}，本地文件搜索暂不可用。</span>
                  {power?.wakeConfigured && (
                    <Button size="md" variant="outline" onClick={() => void runPowerAction('wake')} disabled={!!powerBusy}>
                      <Power size={14} /> 唤醒（WOL）
                    </Button>
                  )}
                </p>
              )}
              <div className="flex gap-2">
                <Input
                  value={evQuery}
                  onChange={(e) => setEvQuery(e.target.value)}
                  onKeyDown={(e) => { if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229) searchEverything() }}
                  placeholder={hostOffline ? 'Windows 主机离线，无法搜索本地文件' : '输入番号或文件名关键词，如 GYAN-022…'}
                  disabled={hostOffline}
                />
                <Button size="md" onClick={searchEverything} disabled={hostOffline || evSearching || !evQuery.trim()}>
                  <Search size={14} />
                  {evSearching ? '搜索中…' : '搜索'}
                </Button>
              </div>
              {evError && <p className="text-xs text-[var(--danger)]">{evError}</p>}
              {evResults.length > 0 && (
                <div className="max-h-64 space-y-1 overflow-y-auto rounded-md border border-[var(--border)] p-2">
                  {evResults.map((h, i) => (
                    <div
                      key={i}
                      className="flex items-center justify-between gap-3 rounded px-2 py-1 text-sm hover:bg-[var(--bg-hover)]"
                    >
                      <div className="min-w-0 flex-1">
                        <p className="truncate font-medium">{h.name}</p>
                        <p className="truncate text-xs text-[var(--text-muted)]">{h.path}</p>
                      </div>
                      <span className="shrink-0 text-xs text-[var(--text-muted)]">
                        {h.isFolder ? '文件夹' : formatSize(h.size)}
                      </span>
                    </div>
                  ))}
                </div>
              )}
              {evSearched && !evSearching && evResults.length === 0 && !evError && (
                <p className="text-sm text-[var(--text-muted)]">无结果</p>
              )}
            </CardContent>
          </Card>

          {/* 在线用户 + 子服务 */}
          <div className="mt-4 grid grid-cols-1 gap-4 xl:grid-cols-2">
            <Card>
              <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
                <CardTitle className="flex items-center gap-2">
                  <Users size={16} /> 在线用户
                </CardTitle>
                <Badge>
                  <Activity size={12} className="mr-1" />
                  {connections?.activeConnections ?? 0} 个连接
                </Badge>
              </CardHeader>
              <CardContent>
                <p className="text-xs text-[var(--text-muted)]">
                  过去 {connections ? Math.round(connections.windowSeconds / 60) : 5} 分钟内活跃的客户端 IP
                </p>
                {connections && connections.clients.length > 0 ? (
                  <div className="mt-3 flex flex-wrap gap-2">
                    {connections.clients.map((ip) => (
                      <Badge key={ip} className="font-mono">
                        {ip}
                      </Badge>
                    ))}
                  </div>
                ) : (
                  <p className="mt-3 text-sm text-[var(--text-muted)]">暂无活跃连接</p>
                )}
              </CardContent>
            </Card>

            <Card>
              <CardHeader>
                <CardTitle className="flex items-center gap-2">
                  <Server size={16} /> 子服务地址
                </CardTitle>
              </CardHeader>
              <CardContent className="space-y-2">
                {status.services.map((s) => (
                  <div key={s.name} className="flex items-start justify-between gap-3 text-sm">
                    <span className="shrink-0 text-[var(--text-muted)]">{s.name}</span>
                    <a
                      href={s.url}
                      target="_blank"
                      rel="noreferrer"
                      className="min-w-0 break-all text-right font-mono text-[var(--accent)] hover:underline"
                    >
                      {s.url}
                    </a>
                  </div>
                ))}
              </CardContent>
            </Card>
          </div>
        </>
      )}
    </div>
  )
}

function formatUptime(seconds: number): string {
  const s = Math.max(0, Math.floor(seconds))
  const d = Math.floor(s / 86400)
  const h = Math.floor((s % 86400) / 3600)
  const m = Math.floor((s % 3600) / 60)
  if (d > 0) return `${d} 天 ${h} 小时`
  if (h > 0) return `${h} 小时 ${m} 分`
  const sec = s % 60
  return `${m} 分 ${sec} 秒`
}

function Sparkline({ values, fixedMax, color }: { values: number[]; fixedMax?: number; color: string }) {
  if (values.length < 2) {
    return <div className="flex h-16 items-center justify-center text-[11px] text-[var(--text-muted)]">采样中…</div>
  }
  const width = 240
  const height = 64
  const pad = 4
  const min = fixedMax != null ? 0 : Math.min(...values)
  let max = fixedMax != null ? fixedMax : Math.max(...values)
  if (max <= min) max = min + 1
  const span = max - min || 1
  const pts = values.map((v, i) => {
    const x = pad + (i / (values.length - 1)) * (width - pad * 2)
    const y = height - pad - ((Math.max(min, Math.min(max, v)) - min) / span) * (height - pad * 2)
    return [x, y] as const
  })
  const line = pts.map(([x, y], i) => `${i === 0 ? 'M' : 'L'}${x.toFixed(1)},${y.toFixed(1)}`).join(' ')
  const area = `${line} L${pts[pts.length - 1][0].toFixed(1)},${height - pad} L${pts[0][0].toFixed(1)},${height - pad} Z`
  return (
    <svg viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none" className="h-16 w-full" role="img" aria-label="资源趋势图">
      <path d={area} fill={color} fillOpacity={0.12} stroke="none" />
      <path d={line} fill="none" stroke={color} strokeWidth={1.5} vectorEffect="non-scaling-stroke" strokeLinejoin="round" strokeLinecap="round" />
    </svg>
  )
}

function MetricTile({ icon, label, value, sub }: { icon: React.ReactNode; label: string; value: string; sub?: string }) {
  return (
    <div className="min-w-0 rounded-lg border border-[var(--border)] bg-[var(--bg)] p-3">
      <div className="flex items-center gap-1.5 text-[11px] text-[var(--text-muted)]">
        {icon}
        <span className="truncate">{label}</span>
      </div>
      <div className="mt-1.5 truncate text-lg font-semibold tabular-nums text-[var(--text)]">{value}</div>
      {sub && <div className="mt-0.5 truncate text-[11px] text-[var(--text-muted)]">{sub}</div>}
    </div>
  )
}

function AppResourceCard({ data }: { data: AppResources }) {
  const history = data.history ?? []
  const cpuSeries = history.map((h) => h.cpuPercent)
  const memSeries = history.map((h) => h.workingSetBytes / 1024 / 1024)
  const peakCpu = cpuSeries.length > 0 ? Math.max(...cpuSeries) : data.cpuPercent
  return (
    <Card className="mt-6">
      <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
        <CardTitle className="flex items-center gap-2">
          <Cpu size={16} /> 当前应用占用
        </CardTitle>
        <span className="text-[11px] text-[var(--text-muted)]">每 3 秒自动刷新 · {data.name}</span>
      </CardHeader>
      <CardContent className="space-y-4">
        <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 xl:grid-cols-5">
          <MetricTile
            icon={<Cpu size={13} />}
            label="CPU 使用率"
            value={`${data.cpuPercent.toFixed(1)}%`}
            sub={`占本机 ${data.cpuCores} 核合计`}
          />
          <MetricTile
            icon={<MemoryStick size={13} />}
            label="内存占用（工作集）"
            value={formatSize(data.workingSetBytes)}
            sub={`占系统 ${data.memoryPercent.toFixed(1)}% · 共 ${formatSize(data.memoryTotalBytes)}`}
          />
          <MetricTile
            icon={<Database size={13} />}
            label="托管堆"
            value={formatSize(data.managedHeapBytes)}
            sub="含索引与 GC 缓存"
          />
          <MetricTile
            icon={<Users size={13} />}
            label="线程数"
            value={String(data.threads)}
            sub={`PID ${data.pid}`}
          />
          <MetricTile
            icon={<Clock size={13} />}
            label="运行时长"
            value={formatUptime(data.uptimeSeconds)}
            sub={`进程启动于 ${new Date(Date.now() - data.uptimeSeconds * 1000).toLocaleString()}`}
          />
        </div>
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div className="min-w-0 rounded-lg border border-[var(--border)] bg-[var(--bg)] p-3">
            <div className="flex items-center justify-between gap-2 text-[11px] text-[var(--text-muted)]">
              <span>CPU 趋势（最近 {Math.max(1, cpuSeries.length)} 次采样）</span>
              <span className="tabular-nums">当前 {data.cpuPercent.toFixed(1)}% · 峰值 {peakCpu.toFixed(1)}%</span>
            </div>
            <div className="mt-2">
              <Sparkline values={cpuSeries} fixedMax={100} color="var(--accent)" />
            </div>
          </div>
          <div className="min-w-0 rounded-lg border border-[var(--border)] bg-[var(--bg)] p-3">
            <div className="flex items-center justify-between gap-2 text-[11px] text-[var(--text-muted)]">
              <span>内存趋势（工作集）</span>
              <span className="tabular-nums">当前 {formatSize(data.workingSetBytes)}</span>
            </div>
            <div className="mt-2">
              <Sparkline values={memSeries} color="var(--success)" />
            </div>
          </div>
        </div>
      </CardContent>
    </Card>
  )
}
