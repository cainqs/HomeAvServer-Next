import { useCallback, useEffect, useState } from 'react'
import { Monitor, RefreshCw } from 'lucide-react'
import { get } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { setCurrentMonitorSource } from '../lib/monitorInput'
import { switchMonitorInput, type MonitorSwitchResponse } from '../lib/monitorSwitch'

interface MonitorSource {
  key: string
  label: string
  desc: string
  enabled: boolean
  actionType?: string
}

interface MonitorInfo {
  available: boolean
  configFile?: string
  profile?: { id: string; name: string; description?: string }
  sources: MonitorSource[]
}

export function DisplaySwitchPage() {
  const [info, setInfo] = useState<MonitorInfo | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [msg, setMsg] = useState<{ ok: boolean; text: string } | null>(null)
  const [switching, setSwitching] = useState<string | null>(null)

  const onLoad = useCallback(async () => {
    setLoading(true)
    setError('')
    setMsg(null)
    try {
      const res = await get<MonitorInfo>('/api/monitor/input')
      setInfo({ ...res, sources: res.sources ?? [] })
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [])

  async function switchTo(source: MonitorSource) {
    setSwitching(source.key)
    setMsg(null)
    try {
      const res: MonitorSwitchResponse = await switchMonitorInput(source.key)
      if (res.ok) {
        let text = `已切换到 ${res.label || source.label}${res.simulated ? '（模拟）' : ''}`
        let okAll = true
        if (res.sync) {
          const parts: string[] = []
          if (res.sync.mouse) {
            if (res.sync.mouse.ok) parts.push(`鼠标→设备${res.sync.mouse.channel}`)
            else { parts.push(`鼠标切换失败：${res.sync.mouse.error || '未知错误'}`); okAll = false }
          }
          if (res.sync.keyboard) {
            if (res.sync.keyboard.ok) parts.push(`键盘→设备${res.sync.keyboard.channel}`)
            else { parts.push(`键盘切换失败：${res.sync.keyboard.error || '未知错误'}`); okAll = false }
          }
          if (parts.length > 0) text += ` · ${parts.join('，')}`
        }
        setMsg({ ok: okAll, text })
        setCurrentMonitorSource(source.key)
      } else {
        setMsg({ ok: false, text: `切换失败：${res.error ?? '未知错误'}` })
      }
    } catch (e) {
      setMsg({ ok: false, text: (e as Error).message })
    } finally {
      setSwitching(null)
    }
  }

  // URL 直达切换：/display?source=<配置输入源 key>
  useEffect(() => {
    const wanted = new URLSearchParams(window.location.search).get('source')
    if (!wanted) return
    let cancelled = false
    void (async () => {
      try {
        const res = await get<MonitorInfo>('/api/monitor/input')
        if (cancelled) return
        const def = (res.sources ?? []).find((s) => s.key.toLowerCase() === wanted.toLowerCase())
        if (def) await switchTo(def)
        window.history.replaceState(null, '', window.location.pathname)
      } catch { /* ignore */ }
    })()
    return () => { cancelled = true }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useEffect(() => { onLoad() }, [onLoad])

  function onMonitorConfigChanged() { void onLoad() }
  useEffect(() => {
    window.addEventListener('homeav:monitor-config-changed', onMonitorConfigChanged)
    return () => window.removeEventListener('homeav:monitor-config-changed', onMonitorConfigChanged)
  }, [])

  const profile = info?.profile
  const sources = info?.sources ?? []

  return (
    <div className="p-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold">
            <Monitor size={18} className="text-[var(--accent)]" />
            显示器切换
          </h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            {profile ? `当前型号：${profile.name}${profile.description ? ` · ${profile.description}` : ''}` : '按服务器端显示器配置文件展示输入源'}
          </p>
        </div>
        <Button variant="outline" size="sm" onClick={onLoad} disabled={loading}>
          <RefreshCw size={14} className={loading ? 'animate-spin' : ''} />
          刷新
        </Button>
      </div>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className={`mt-3 text-sm ${msg.ok ? 'text-emerald-400' : 'text-[var(--danger)]'}`}>{msg.text}</p>}

      {info && !info.available && (
        <p className="mt-3 rounded-lg border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-sm text-amber-400">
          当前服务所在机器不支持切换：需要 macOS，且配置为 m1ddc 时需安装 m1ddc（brew install m1ddc）并使显示器接该本机。
        </p>
      )}

      {loading ? (
        <p className="mt-8 text-center text-sm text-[var(--text-muted)]">加载中...</p>
      ) : sources.length === 0 ? (
        <p className="mt-8 text-center text-sm text-[var(--text-muted)]">当前显示器配置没有输入源，请在配置中心「显示器切换」中编辑配置文件。</p>
      ) : (
        <div className="mt-6 grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
          {sources.map((s) => {
            const unavailable = !s.enabled || (info ? !info.available : false)
            const isBusy = switching === s.key
            return (
              <Card key={s.key} className={unavailable || isBusy ? 'grayscale opacity-45' : undefined}>
                <CardContent className="flex flex-col items-center gap-3 py-6 text-center">
                  <span className="text-sm font-semibold">{s.label}</span>
                  <span className="text-xs text-[var(--text-muted)]">{s.desc || s.actionType || ''}</span>
                  <Button
                    variant={isBusy ? 'secondary' : unavailable ? 'outline' : 'default'}
                    size="sm"
                    className="w-full"
                    disabled={unavailable || switching != null}
                    onClick={() => switchTo(s)}
                  >
                    {isBusy ? '切换中...' : unavailable ? '不可用' : '切换到此输入'}
                  </Button>
                </CardContent>
              </Card>
            )
          })}
        </div>
      )}
    </div>
  )
}
