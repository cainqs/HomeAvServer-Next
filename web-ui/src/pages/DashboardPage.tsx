import { useCallback, useEffect, useState } from 'react'
import { Activity, Bell, Cloud, Database, RefreshCw, Save, Search, Send, Server, ShieldCheck, Users } from 'lucide-react'
import { get, post } from '../api/client'
import { Badge } from '../components/ui/badge'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Select } from '../components/ui/select'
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

interface DashboardStatus {
  timestamp?: string
  redis: RedisHealth
  db: DbHealth
  bark: BarkHealth
  flaresolverr: ReachableHealth
  scrapling?: ReachableHealth
  fetchMode?: string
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

interface D115Session {
  cookie: string
  userAgent: string
  updatedAt?: number | null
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
  const [fetchMode, setFetchMode] = useState('flareSolverr')
  const [savingMode, setSavingMode] = useState(false)
  const [modeResult, setModeResult] = useState('')
  const [d115, setD115] = useState<D115Session>({ cookie: '', userAgent: '', updatedAt: null })
  const [d115Msg, setD115Msg] = useState('')

  const load = useCallback(async () => {
    setLoading(true)
    setError('')
    try {
      const [s, c] = await Promise.all([
        get<DashboardStatus>('/api/dashboard/status'),
        get<Connections>('/api/dashboard/connections'),
      ])
      setStatus(s)
      setConnections(c)
      setLastUpdate(new Date().toLocaleTimeString())
      setFetchMode(s.fetchMode ?? 'flareSolverr')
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
  }, [])

  useEffect(() => {
    load()
  }, [load])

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

  async function saveFetchMode() {
    setSavingMode(true)
    setModeResult('')
    try {
      await post('/api/fetcher-config', { fetchMode })
      setModeResult('已保存，立即生效')
      await load()
    } catch (e) {
      setModeResult(`保存失败：${(e as Error).message}`)
    } finally {
      setSavingMode(false)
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
      <div className="flex items-center justify-between">
        <div>
          <h1 className="text-xl font-semibold">仪表盘</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">各组件连接情况与在线用户</p>
        </div>
        <Button variant="outline" onClick={load} disabled={loading}>
          <RefreshCw size={15} className={loading ? 'animate-spin' : ''} />
          刷新{lastUpdate ? ` · ${lastUpdate}` : ''}
        </Button>
      </div>

      {error && <p className="mt-4 text-sm text-[var(--danger)]">{error}</p>}

      {!status && loading && (
        <div className="mt-8 text-sm text-[var(--text-muted)]">加载中...</div>
      )}

      {status && (
        <>
          {/* 组件健康状态 */}
          <div className="mt-6 grid grid-cols-1 gap-4 sm:grid-cols-2 xl:grid-cols-4">
            <Card>
              <CardHeader className="flex flex-row items-center justify-between">
                <CardTitle className="flex items-center gap-2">
                  <Database size={16} /> Redis
                </CardTitle>
                <StatusDot ok={status.redis.connected} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row label="地址" value={status.redis.host} />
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
              <CardHeader className="flex flex-row items-center justify-between">
                <CardTitle className="flex items-center gap-2">
                  <Server size={16} /> PostgreSQL
                </CardTitle>
                <StatusDot ok={status.db.connected} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row label="地址" value={status.db.port ? `${status.db.host}:${status.db.port}` : status.db.host} />
                <Row label="数据库" value={status.db.database} />
                <Row label="状态" value={status.db.connected ? '已连接' : '断开'} />
                <Row label="影片数" value={status.db.videoCount?.toLocaleString()} />
                <Row label="版本" value={status.db.version} />
                {status.db.error && <p className="text-xs text-[var(--danger)]">{status.db.error}</p>}
              </CardContent>
            </Card>

            <Card>
              <CardHeader className="flex flex-row items-center justify-between">
                <CardTitle className="flex items-center gap-2">
                  <Bell size={16} /> Bark 推送
                </CardTitle>
                <StatusDot ok={status.bark.reachable} />
              </CardHeader>
              <CardContent className="space-y-1.5">
                <Row label="地址" value={status.bark.url} />
                <Row label="状态" value={status.bark.reachable ? '可达' : '不可达'} />
                {status.bark.error && <p className="text-xs text-[var(--danger)]">{status.bark.error}</p>}
                {(status.bark.targets?.length ?? 0) > 0 && (
                  <div className="mt-2">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-xs text-[var(--text-muted)]">发送给（单选 / 多选）</span>
                      <button
                        type="button"
                        className="text-xs text-[var(--accent)] hover:underline"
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
                    onKeyDown={(e) => e.key === 'Enter' && sendBark()}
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
              <CardHeader className="flex flex-row items-center justify-between">
                <CardTitle className="flex items-center gap-2">
                  <ShieldCheck size={16} /> 抓取方式
                </CardTitle>
                <Badge>{fetchMode === 'scrapling' ? 'Scrapling' : 'FlareSolverr'}</Badge>
              </CardHeader>
              <CardContent className="space-y-3">
                <div className="flex gap-2">
                  <Select value={fetchMode} onChange={(e) => setFetchMode(e.target.value)}>
                    <option value="flareSolverr">FlareSolverr（Docker 浏览器）</option>
                    <option value="scrapling">Scrapling（无头浏览器）</option>
                  </Select>
                  <Button
                    size="md"
                    onClick={saveFetchMode}
                    disabled={savingMode || fetchMode === status.fetchMode}
                  >
                    {savingMode ? '保存中…' : '保存'}
                  </Button>
                </div>
                {modeResult && <p className="text-xs text-[var(--text-muted)]">{modeResult}</p>}

                <div className="space-y-1.5">
                  <div className="flex items-center justify-between gap-3 text-sm">
                    <span className="flex items-center gap-2 text-[var(--text-muted)]">
                      <StatusDot ok={status.flaresolverr.reachable} /> FlareSolverr
                    </span>
                    <span className="min-w-0 break-all font-medium text-[var(--text)]">
                      {status.flaresolverr.reachable ? '可达' : '不可达'}
                    </span>
                  </div>
                  <Row label="地址" value={status.flaresolverr.url} />
                  {status.flaresolverr.error && (
                    <p className="text-xs text-[var(--danger)]">{status.flaresolverr.error}</p>
                  )}

                  <div className="flex items-center justify-between gap-3 text-sm">
                    <span className="flex items-center gap-2 text-[var(--text-muted)]">
                      <StatusDot ok={status.scrapling?.reachable ?? false} /> Scrapling
                    </span>
                    <span className="min-w-0 break-all font-medium text-[var(--text)]">
                      {status.scrapling?.reachable ? '可达' : '不可达'}
                    </span>
                  </div>
                  <Row label="地址" value={status.scrapling?.url} />
                  {status.scrapling && !status.scrapling.reachable && status.scrapling.error && (
                    <p className="text-xs text-[var(--danger)]">{status.scrapling.error}</p>
                  )}
                </div>
              </CardContent>
            </Card>
          </div>

          {/* 115 登录会话（共享缓存：WinForms 面板与这里都会读写） */}
          <Card className="mt-4">
            <CardHeader className="flex flex-row items-center justify-between">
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
                  当前为空：未获取或已过期。（Windows 端「115 会话保鲜」每 30 分钟刷新一次；也可手动填写下方保存。）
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
            <CardHeader className="flex flex-row items-center justify-between">
              <CardTitle className="flex items-center gap-2">
                <Search size={16} /> Everything 搜索
              </CardTitle>
              <StatusDot ok={status.everything?.reachable ?? false} />
            </CardHeader>
            <CardContent className="space-y-3">
              <Row label="地址" value={status.everything?.url} />
              <div className="flex gap-2">
                <Input
                  value={evQuery}
                  onChange={(e) => setEvQuery(e.target.value)}
                  onKeyDown={(e) => e.key === 'Enter' && searchEverything()}
                  placeholder="输入番号或文件名，如 GYAN-022…"
                />
                <Button size="md" onClick={searchEverything} disabled={evSearching || !evQuery.trim()}>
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
              <CardHeader className="flex flex-row items-center justify-between">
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
                  <div key={s.name} className="flex items-center justify-between gap-3 text-sm">
                    <span className="text-[var(--text-muted)]">{s.name}</span>
                    <a
                      href={s.url}
                      target="_blank"
                      rel="noreferrer"
                      className="font-mono text-[var(--accent)] hover:underline"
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
