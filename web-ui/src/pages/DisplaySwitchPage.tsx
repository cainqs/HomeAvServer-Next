import { useCallback, useEffect, useState } from 'react'
import { Monitor, RefreshCw } from 'lucide-react'
import { get, post } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'

interface MonitorInfo {
  available: boolean
  sources: string[]
}

interface SwitchRes {
  ok: boolean
  input?: string
  code?: number
  error?: string
}

interface SourceDef {
  key: string
  label: string
  desc: string
  enabled: boolean
}

// 输入源全部露出：hdmi1/typec 实测（144/209）；hdmi2/dp 为候选码（145/208），当前接口硬件未实测/可能无设备。
const SOURCES: SourceDef[] = [
  { key: 'hdmi1', label: 'HDMI 1', desc: 'Windows 台式机（实测）', enabled: true },
  { key: 'typec', label: 'Type-C', desc: 'Mac mini（实测 209）', enabled: true },
  { key: 'hdmi2', label: 'HDMI 2', desc: '候选码 145', enabled: true },
  { key: 'dp', label: 'DP', desc: '候选码 208', enabled: true },
]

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
      setInfo(res)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [])

  // URL 直达切换：/display?source=hdmi1|typec|hdmi2|dp —— Siri 快捷指令/主屏幕书签贴链接即可一键切
  useEffect(() => {
    const wanted = new URLSearchParams(window.location.search).get('source')
    if (!wanted) return
    const def = SOURCES.find((s) => s.key === wanted)
    if (def) {
      switchTo(def)
      // 清掉 query，避免刷新再次触发
      window.history.replaceState(null, '', window.location.pathname)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useEffect(() => {
    onLoad()
  }, [onLoad])

  async function switchTo(source: SourceDef) {
    setSwitching(source.key)
    setMsg(null)
    try {
      const res = await post<SwitchRes>('/api/monitor/input', { source: source.key })
      if (res.ok) {
        setMsg({ ok: true, text: `已切换到 ${source.label}` })
      } else {
        setMsg({ ok: false, text: `切换失败：${res.error ?? '未知错误'}` })
      }
    } catch (e) {
      setMsg({ ok: false, text: (e as Error).message })
    } finally {
      setSwitching(null)
    }
  }

  return (
    <div className="p-6">
      <div className="flex items-center justify-between">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-semibold">
            <Monitor size={18} className="text-[var(--accent)]" />
            显示器切换
          </h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">显示器 输入源切换（本机需 macOS + m1ddc）</p>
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
          当前服务所在机器不支持切换：需要 macOS 且安装 m1ddc（brew install m1ddc），且显示器接该本机。
        </p>
      )}

      {loading ? (
        <p className="mt-8 text-center text-sm text-[var(--text-muted)]">加载中...</p>
      ) : (
        <div className="mt-6 grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
          {SOURCES.map((s) => {
            const unavailable = !s.enabled || (info ? !info.available : false)
            const isBusy = switching === s.key
            return (
              <Card key={s.key} className={unavailable || isBusy ? 'grayscale opacity-45' : undefined}>
                <CardContent className="flex flex-col items-center gap-3 py-6 text-center">
                  <span className="text-sm font-semibold">{s.label}</span>
                  <span className="text-xs text-[var(--text-muted)]">{s.desc}</span>
                  <Button
                    variant={isBusy ? 'secondary' : unavailable ? 'outline' : 'default'}
                    size="sm"
                    className="w-full"
                    disabled={unavailable || switching != null}
                    onClick={() => switchTo(s)}
                  >
                    {isBusy ? '切换中...' : unavailable ? '暂不支持' : '切换到此输入'}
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