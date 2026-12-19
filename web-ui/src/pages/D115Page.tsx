import { useEffect, useRef, useState } from 'react'
import { get, post, put } from '../api/client'
import { getDesktopNative } from '../lib/desktop'
import { copyText } from '../lib/clipboard'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'

interface SessionInfo {
  ok: boolean
  cookie: string
  userAgent: string
  updatedAt: number | null
}

interface StatusInfo {
  ok: boolean
  cookieLength?: number
  userAgentLength?: number
  msg?: string
}

function fmtTs(secs: number | null | undefined): string {
  if (!secs) return ''
  try {
    return new Date(secs * 1000).toLocaleString()
  } catch {
    return ''
  }
}

/**
 * 115 网盘页：
 *  1) 会话状态（实时可用置顶）
 *  2) Chrome 扩展安装（自动上传登录态，扩展本身仍在后台认领批量离线任务）
 *  3) 跨主机共享输入框（server / client SSE 实时同步，复制磁力链接用；任务详情页「追加115」写入这里）
 * 网盘浏览/搜索/离线任务列表/批量添加离线下载的页面入口已移除，对应后端端点保留。
 */
export function D115Page() {
  // ── 会话状态 ──
  const [session, setSession] = useState<SessionInfo | null>(null)
  const [status, setStatus] = useState<StatusInfo | null>(null)
  const [statusLoading, setStatusLoading] = useState(false)

  // ── Chrome 扩展安装引导 ──
  const [extInfo, setExtInfo] = useState<{ available: boolean; path: string; chromePath: string; serverUrl?: string; steps: string[]; extensionPageUrl: string; cdpPort: number; defaultProfileDir: string } | null>(null)
  const [extBusy, setExtBusy] = useState('')
  const [extNotice, setExtNotice] = useState('')
  const [extError, setExtError] = useState('')
  const [preparedPath, setPreparedPath] = useState('')

  // ── 跨主机共享输入框（server / client 实时同步，用于复制磁力链接）──
  const [sharedText, setSharedText] = useState('')
  const [sharedUpdatedAt, setSharedUpdatedAt] = useState(0)
  const [sharedBy, setSharedBy] = useState('')
  const [sharedHint, setSharedHint] = useState('')
  const [sharedConnected, setSharedConnected] = useState(false)
  const sharedTextRef = useRef('')
  const sharedVersionRef = useRef(0)
  const sharedEditSeqRef = useRef(0)   // 本地编辑序号；与 saved 不等 = 有未同步的本地修改
  const sharedSavedSeqRef = useRef(0)
  const sharedSavingRef = useRef(false)
  const sharedTimerRef = useRef<number | null>(null)
  const sharedHintTimerRef = useRef<number | null>(null)
  const sharedClientRef = useRef<string>((() => {
    try {
      const old = sessionStorage.getItem('homeav_shared_clipboard_client')
      if (old) return old
      const id = Math.random().toString(36).slice(2, 8)
      sessionStorage.setItem('homeav_shared_clipboard_client', id)
      return id
    } catch { return Math.random().toString(36).slice(2, 8) }
  })())

  async function flushSharedClipboard(): Promise<void> {
    if (sharedSavingRef.current) return
    const seq = sharedEditSeqRef.current
    if (seq === sharedSavedSeqRef.current) return
    const text = sharedTextRef.current
    sharedSavingRef.current = true
    let saved = false
    try {
      const r = await put<{ ok: boolean; text?: string; version?: number; updatedAt?: number; updatedBy?: string }>('/api/shared/clipboard', {
        text,
        updatedBy: `${getDesktopNative() ? 'client' : 'web'}:${sharedClientRef.current}`,
      })
      if (r?.ok) {
        saved = true
        sharedSavedSeqRef.current = seq
        if (sharedTextRef.current === text) {
          sharedVersionRef.current = r.version ?? sharedVersionRef.current
          setSharedUpdatedAt(r.updatedAt ?? 0)
          setSharedBy(r.updatedBy ?? '')
        }
      }
    } catch { /* 忽略：下方延迟重试 */ }
    finally {
      sharedSavingRef.current = false
      if (sharedEditSeqRef.current !== sharedSavedSeqRef.current) {
        // 保存期间又有新编辑：继续提交最新内容；保存失败则 1.5 秒后重试，避免死循环
        if (saved) void flushSharedClipboard()
        else if (sharedTimerRef.current == null) {
          sharedTimerRef.current = window.setTimeout(() => {
            sharedTimerRef.current = null
            void flushSharedClipboard()
          }, 1500)
        }
      }
    }
  }

  // 应用远端快照：本地有未提交修改/正在保存/防抖计时中时不覆盖本地输入
  function applyRemoteShared(r: { text?: string; version?: number; updatedAt?: number; updatedBy?: string }): void {
    if (sharedEditSeqRef.current !== sharedSavedSeqRef.current || sharedSavingRef.current || sharedTimerRef.current != null) return
    const ver = r.version ?? 0
    const text = r.text ?? ''
    if (ver !== sharedVersionRef.current || text !== sharedTextRef.current) {
      sharedVersionRef.current = ver
      sharedTextRef.current = text
      sharedSavedSeqRef.current = sharedEditSeqRef.current
      setSharedText(text)
      setSharedUpdatedAt(r.updatedAt ?? 0)
      setSharedBy(r.updatedBy ?? '')
    }
  }

  // SSE 断线期间的兜底轮询（SSE 正常时仅每 5 秒做一次一致性校验）
  async function pollSharedClipboard(): Promise<void> {
    if (sharedEditSeqRef.current !== sharedSavedSeqRef.current || sharedSavingRef.current || sharedTimerRef.current != null) return
    try {
      const r = await get<{ ok: boolean; text?: string; version?: number; updatedAt?: number; updatedBy?: string }>('/api/shared/clipboard')
      if (!r?.ok) return
      applyRemoteShared(r)
    } catch { /* ignore polling errors */ }
  }

  function onSharedTextChange(text: string) {
    sharedTextRef.current = text
    setSharedText(text)
    sharedEditSeqRef.current += 1
    if (sharedTimerRef.current != null) window.clearTimeout(sharedTimerRef.current)
    // 短防抖：停止按键 120ms 后立即 PUT，服务端再经 SSE 毫秒级推给其它端
    sharedTimerRef.current = window.setTimeout(() => {
      sharedTimerRef.current = null
      void flushSharedClipboard()
    }, 120)
  }

  function clearSharedText() {
    sharedTextRef.current = ''
    setSharedText('')
    sharedEditSeqRef.current += 1
    if (sharedTimerRef.current != null) { window.clearTimeout(sharedTimerRef.current); sharedTimerRef.current = null }
    void flushSharedClipboard()
  }

  function showSharedHint(msg: string) {
    setSharedHint(msg)
    if (sharedHintTimerRef.current != null) window.clearTimeout(sharedHintTimerRef.current)
    sharedHintTimerRef.current = window.setTimeout(() => setSharedHint(''), 2500)
  }

  async function copySharedText() {
    const text = sharedTextRef.current
    if (!text) return
    const ok = await copyText(text)
    showSharedHint(ok ? `已复制 ${text.length} 个字符到剪贴板` : '复制失败，请手动全选复制')
  }

  useEffect(() => {
    void pollSharedClipboard()
    let es: EventSource | null = null
    try {
      let url = '/api/shared/clipboard/stream'
      const tk = localStorage.getItem('avAuthToken')
      if (tk) url += `?token=${encodeURIComponent(tk)}`
      es = new EventSource(url)
      es.onopen = () => setSharedConnected(true)
      es.onmessage = (ev) => {
        try {
          const d = JSON.parse(ev.data)
          if (d && d.ok !== false) applyRemoteShared(d)
        } catch { /* ignore malformed */ }
      }
      es.onerror = () => setSharedConnected(false) // EventSource 会自动重连
    } catch { setSharedConnected(false) }
    const t = window.setInterval(() => { void pollSharedClipboard() }, 5000)
    const onFocus = () => { void pollSharedClipboard() }
    window.addEventListener('focus', onFocus)
    return () => {
      es?.close()
      window.clearInterval(t)
      window.removeEventListener('focus', onFocus)
      if (sharedTimerRef.current != null) { window.clearTimeout(sharedTimerRef.current); void flushSharedClipboard() }
      if (sharedHintTimerRef.current != null) window.clearTimeout(sharedHintTimerRef.current)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  async function loadSession() {
    try {
      setSession(await get<SessionInfo>('/api/d115/session'))
    } catch {
      /* 无碍 */
    }
  }

  async function checkStatus() {
    setStatusLoading(true)
    try {
      setStatus(await get<StatusInfo>('/api/d115/status'))
    } catch (e) {
      setStatus({ ok: false, msg: (e as Error).message })
    } finally {
      setStatusLoading(false)
    }
  }

  async function loadExtInfo() {
    try {
      setExtInfo(await get('/api/d115/extension/info'))
    } catch {
      /* 旧服务端无此端点 */
    }
  }

  async function prepareExtension() {
    setExtBusy('prepare')
    setExtError('')
    setExtNotice('')
    try {
      const native = getDesktopNative()
      if (native?.platform === 'windows') {
        const res = await native.prepareExtension()
        if (res.ok && res.path) {
          setPreparedPath(res.path)
          setExtNotice(`已在客户端解压扩展文件夹：${res.path}（复制该路径，在客户端 Chrome「加载已解压的扩展程序」中选择它）`)
        } else setExtError(res.error || '准备扩展文件夹失败')
        return
      }
      const res = await post<{ ok: boolean; path?: string; error?: string }>('/api/d115/extension/prepare')
      if (res.ok && res.path) {
        setPreparedPath(res.path)
        setExtNotice(`已解压扩展文件夹：${res.path}（在 Chrome「加载已解压的扩展程序」中选择它）`)
      } else setExtError(res.error || '准备扩展文件夹失败')
    } catch (e) {
      setExtError((e as Error).message)
    } finally {
      setExtBusy('')
    }
  }

  async function openChromeExtensions() {
    setExtBusy('open')
    setExtError('')
    setExtNotice('')
    try {
      const native = getDesktopNative()
      if (native?.platform === 'windows') {
        const res = await native.openChromeExtensions()
        if (res.ok) setExtNotice('已在客户端浏览器打开扩展程序页（chrome://extensions/）')
        else setExtError(res.error || '打开失败')
        return
      }
      const res = await post<{ ok: boolean; browser?: string; msg?: string }>('/api/d115/extension/open-chrome-extensions')
      if (res.ok) setExtNotice(`已在 ${res.browser || '浏览器'} 打开扩展程序页（chrome://extensions/）`)
      else setExtError(res.msg || '打开失败')
    } catch (e) {
      setExtError((e as Error).message)
    } finally {
      setExtBusy('')
    }
  }

  useEffect(() => {
    void loadSession()
    void checkStatus()
    void loadExtInfo()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  const sessionValid = !!(session && session.cookie)
  const statusValid = !!(status && status.ok)

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">115 网盘</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        查看 115 网盘登录态是否可用，安装 Chrome 扩展自动上传登录 Cookie；共享输入框用于在服务端与客户端之间实时复制磁力链接。
      </p>

      {/* ① 会话状态：实时可用置顶 */}
      <Card className="mt-6">
        <CardContent className="pt-5">
          <div className="flex flex-wrap items-center gap-4 text-sm">
            <span>
              实时可用：
              <b className={statusValid ? 'text-[var(--success)]' : 'text-[var(--danger)]'}>
                {statusLoading ? '检查中…' : statusValid ? '是' : '否'}
              </b>
              {!statusValid && status?.msg ? `（${status.msg}）` : ''}
            </span>
            <Button variant="outline" size="sm" onClick={checkStatus} disabled={statusLoading}>
              重检会话
            </Button>
            <span className="text-[var(--text-muted)]">
              Redis 缓存会话：
              <b className={sessionValid ? 'text-[var(--success)]' : 'text-[var(--danger)]'}>
                {sessionValid ? '有' : '空'}
              </b>
              {session?.updatedAt ? `（上次写入 ${fmtTs(session.updatedAt)}）` : ''}
            </span>
            <span className="text-xs text-[var(--text-muted)]">
              提示：会话来自共享 Redis（由下方 Chrome 扩展自动上传，或在仪表盘 115 会话卡片手动粘贴保存）。
            </span>
          </div>
        </CardContent>
      </Card>

      {/* ② Chrome 扩展安装引导 */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>Chrome 扩展安装（自动上传 115 登录态）</CardTitle>
        </CardHeader>
        <CardContent className="pt-4">
          <p className="text-xs text-[var(--text-muted)]">
            安装扩展后，在 Chrome 中登录 115 即可每 30 分钟自动把登录 Cookie 上传到本服务（POST /api/d115/session），无需手动粘贴或保持调试端口常开。
          </p>
          <div className="mt-3 flex flex-wrap gap-2">
            <a href="/api/d115/extension/zip" download>
              <Button variant="outline" size="sm">下载扩展 zip</Button>
            </a>
            <Button variant="outline" size="sm" onClick={prepareExtension} disabled={extBusy === 'prepare'}>
              {extBusy === 'prepare' ? '准备中…' : '准备本地文件夹'}
            </Button>
            <Button variant="outline" size="sm" onClick={openChromeExtensions} disabled={extBusy === 'open'}>
              打开 chrome://extensions/
            </Button>
          </div>
          {preparedPath && (
            <p className="mt-2 break-all rounded bg-[var(--bg-hover)] px-2 py-1 text-xs">
              扩展文件夹：<code>{preparedPath}</code>
            </p>
          )}
          {extNotice && <p className="mt-2 text-xs text-[var(--success)]">{extNotice}</p>}
          {extError && <p className="mt-2 text-xs text-[var(--danger)]">{extError}</p>}
          {(extInfo?.steps?.length ?? 0) > 0 && (
            <ol className="mt-3 list-decimal space-y-1 pl-5 text-xs text-[var(--text-muted)]">
              {extInfo!.steps.map((step, i) => (
                <li key={i}>{step}</li>
              ))}
            </ol>
          )}
          {extInfo?.serverUrl && (
            <p className="mt-2 text-xs text-[var(--text-muted)]">
              当前服务地址：<code>{extInfo.serverUrl}</code>（下载/准备的扩展默认使用该地址；如端口已修改请重新下载或准备扩展）
            </p>
          )}
          {extInfo && !extInfo.available && (
            <p className="mt-2 text-xs text-[var(--danger)]">服务端未找到 extensions/115-session-uploader 目录（构建时未携带扩展资源）。</p>
          )}
        </CardContent>
      </Card>

      {/* ③ 跨主机共享输入框：server / client 实时同步，用于跨主机复制磁力链接 */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>共享输入框（跨主机实时同步）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-3">
          <p className="text-xs text-[var(--text-muted)]">
            服务端网页与客户端桌面 App 共用这一个输入框：任一端粘贴 / 修改 / 清空，另一端实时（SSE 推送）同步；用于跨主机复制磁力链接。「一键复制」把当前内容复制到本机剪贴板。
          </p>
          <textarea
            className="min-h-28 w-full rounded-lg border border-[var(--border)] bg-[var(--bg-input)] px-3 py-2 font-mono text-xs text-[var(--text)] shadow-[inset_0_1px_2px_rgb(0_0_0/0.25)] transition placeholder:text-[var(--text-muted)] focus:border-[var(--accent)] focus:ring-2 focus:ring-[var(--ring)]"
            placeholder="在这里粘贴磁力链接 / 文本，另一端会实时看到…"
            value={sharedText}
            onChange={(e) => onSharedTextChange(e.target.value)}
          />
          <div className="flex flex-wrap items-center gap-2">
            <Button onClick={copySharedText} disabled={!sharedText}>
              一键复制
            </Button>
            <Button variant="outline" onClick={clearSharedText} disabled={!sharedText}>
              清空
            </Button>
            <span className="text-xs text-[var(--text-muted)]">
              {sharedConnected ? '实时同步中（已连接）' : '实时连接中…'} · {sharedUpdatedAt
                ? `最近更新 ${new Date(sharedUpdatedAt).toLocaleTimeString()}${sharedBy ? `（${sharedBy.startsWith('client:') ? '客户端' : '网页'}）` : ''}`
                : '暂无内容'}
            </span>
            {sharedHint && <span className="text-xs text-[var(--success)]">{sharedHint}</span>}
          </div>
        </CardContent>
      </Card>
    </div>
  )
}
