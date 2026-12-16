import { useCallback, useEffect, useState } from 'react'
import { ArrowLeftRight, RefreshCw, Zap } from 'lucide-react'
import { get, post } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Select } from '../components/ui/select'
import { Spinner } from '../components/ui/spinner'

interface ProxyGroup {
  name: string
  type: string
  now: string
  nodes: { name: string }[]
}

interface MainToggle {
  name: string
  directNode: string
  fastNode: string
  now: string
  isDirect: boolean
}

export function OpenClashPage() {
  const [groups, setGroups] = useState<ProxyGroup[]>([])
  const [main, setMain] = useState<MainToggle | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [msg, setMsg] = useState('')
  const [selected, setSelected] = useState<Record<string, string>>({})
  const [switching, setSwitching] = useState<string | null>(null)
  const [toggling, setToggling] = useState(false)
  const [delay, setDelay] = useState<Record<string, { testing: boolean; value: number | null }>>({})

  const onLoad = useCallback(async () => {
    setLoading(true)
    setError('')
    setMsg('')
    try {
      const res = await get<{ groups: ProxyGroup[]; main?: MainToggle }>('/api/openclash/proxies')
      const gs = res.groups ?? []
      setGroups(gs)
      setMain(res.main ?? null)
      const init: Record<string, string> = {}
      gs.forEach((g) => {
        init[g.name] = g.now
      })
      setSelected(init)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    onLoad()
  }, [onLoad])

  async function onSwitch(group: string) {
    const node = selected[group]
    if (!node) return
    setSwitching(group)
    setMsg('')
    try {
      const res = await post<{ success: boolean }>('/api/openclash/switch', { group, node })
      setMsg(res.success ? `已切换「${group}」到 ${node}` : `切换失败`)
      if (res.success) {
        setGroups((prev) => prev.map((g) => (g.name === group ? { ...g, now: node } : g)))
      }
    } catch (e) {
      setMsg((e as Error).message)
    } finally {
      setSwitching(null)
    }
  }

  async function onDelay(node: string) {
    setDelay((prev) => ({ ...prev, [node]: { testing: true, value: null } }))
    try {
      const res = await post<{ delay: number }>('/api/openclash/delay', { node })
      setDelay((prev) => ({ ...prev, [node]: { testing: false, value: res.delay } }))
    } catch (e) {
      setDelay((prev) => ({ ...prev, [node]: { testing: false, value: -1 } }))
      setMsg((e as Error).message)
    }
  }

  async function onToggleDirect() {
    setToggling(true)
    setMsg('')
    try {
      const res = await post<{ success: boolean; now?: string; error?: string }>('/api/openclash/toggle-direct')
      if (res.success) {
        setMsg(`已切换到 ${res.now}`)
        await onLoad()
      } else {
        setMsg(`切换失败：${res.error ?? ''}`)
      }
    } catch (e) {
      setMsg((e as Error).message)
    } finally {
      setToggling(false)
    }
  }

  function fmtDelay(v: number | null): string {
    if (v === null) return '—'
    if (v < 0) return '超时'
    return `${v} ms`
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">OpenClash</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">代理节点管理</p>

      <div className="mt-6 flex gap-2">
        <Button onClick={onLoad} disabled={loading}>
          <RefreshCw size={15} className={loading ? 'animate-spin' : ''} />
          {loading ? '加载中...' : '刷新分组'}
        </Button>
      </div>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className="mt-3 text-sm text-[var(--text)]">{msg}</p>}

      {/* 主分组：直连 / 最快 一键切换（与 WinForms 一致） */}
      {main && (
        <Card className="mt-4 border-[var(--border)]">
          <CardHeader className="flex flex-row items-center justify-between">
            <CardTitle className="flex items-center gap-2">
              <Zap size={16} className="text-[var(--accent)]" />
              {main.name}
            </CardTitle>
          </CardHeader>
          <CardContent className="flex flex-wrap items-center gap-3">
            <span className="text-sm text-[var(--text-muted)]">当前路线：</span>
            <span
              className={`rounded-md px-3 py-1 text-sm font-semibold ${
                main.isDirect
                  ? 'bg-emerald-500/15 text-emerald-400'
                  : 'bg-amber-500/15 text-amber-400'
              }`}
            >
              {main.isDirect ? '直连 DIRECT' : '最快路线'}
            </span>
            <Button
              variant="secondary"
              onClick={onToggleDirect}
              disabled={toggling}
              className="ml-auto"
            >
              <ArrowLeftRight size={15} />
              {toggling ? '切换中...' : main.isDirect ? '切换到最快路线' : '切换到直连 DIRECT'}
            </Button>
          </CardContent>
        </Card>
      )}

      <div className="mt-4 space-y-3">
        {groups.map((g) => (
          <Card key={g.name}>
            <CardHeader className="flex flex-row items-center justify-between">
              <CardTitle className="flex items-center gap-2">
                <Zap size={15} className="text-[var(--accent)]" />
                {g.name}
                <span className="text-xs font-normal text-[var(--text-muted)]">{g.type}</span>
              </CardTitle>
              <span className="text-xs text-[var(--text-muted)]">当前：{g.now}</span>
            </CardHeader>
            <CardContent className="flex gap-2">
              <Select
                className="flex-1"
                value={selected[g.name] ?? g.now}
                onChange={(e) => setSelected((prev) => ({ ...prev, [g.name]: e.target.value }))}
              >
                {g.nodes.map((n) => (
                  <option key={n.name} value={n.name}>
                    {n.name}
                  </option>
                ))}
              </Select>
              <Button onClick={() => onSwitch(g.name)} disabled={switching === g.name}>
                {switching === g.name ? '切换中...' : '切换'}
              </Button>
              <Button
                variant="outline"
                onClick={() => {
                  const node = selected[g.name] ?? g.now
                  if (node) onDelay(node)
                }}
              >
                {delay[selected[g.name] ?? g.now]?.testing ? '测延迟中...' : '测延迟'}
              </Button>
              {(() => {
                const node = selected[g.name] ?? g.now
                const d = node ? delay[node] : undefined
                return d && !d.testing ? (
                  <span className="self-center text-sm text-[var(--text-muted)]">{fmtDelay(d.value)}</span>
                ) : null
              })()}
            </CardContent>
          </Card>
        ))}
      </div>

      {groups.length === 0 && !loading && !error && (
        <p className="mt-8 text-center text-sm text-[var(--text-muted)]">点击「刷新分组」加载节点</p>
      )}
    </div>
  )
}
