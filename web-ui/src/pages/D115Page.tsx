import { useEffect, useRef, useState } from 'react'
import { get, post, put } from '../api/client'
import { getDesktopNative } from '../lib/desktop'
import { copyText } from '../lib/clipboard'
import { Power } from 'lucide-react'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { confirmDialog } from '../lib/confirm'
import { hostOfflineText, isHostOffline, usePowerStatus, wakePowerHost } from '../lib/power'
import { cn } from '../lib/utils'

interface CloudLocalEntry {
  name: string
  path: string
  isDir: boolean
  size: number
}

interface CloudLocalTask {
  key: string
  name: string
  isDir: boolean
  size: number
  sizeText: string
  timeText: string
  code: string
  localExists: boolean
  localEntries: CloudLocalEntry[]
}

interface CloudLocalRes {
  ok: boolean
  msg?: string
  warning?: string
  hostOffline?: boolean
  hostName?: string
  wakeConfigured?: boolean
  scannedAt?: number
  localDirs?: string[]
  totalItems?: number
  localMatched?: number
  localEntryCount?: number
  items?: CloudLocalTask[]
}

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

  // ── 云下载本地状态（115 云下载任务 × 本地 Download/115 顶层条目）──
  const [cloudData, setCloudData] = useState<CloudLocalRes | null>(null)
  const [cloudOffline, setCloudOffline] = useState<CloudLocalRes | null>(null)
  const [cloudLoading, setCloudLoading] = useState(false)
  const [cloudError, setCloudError] = useState('')
  const [cloudNotice, setCloudNotice] = useState('')
  const [cloudQuery, setCloudQuery] = useState('')
  const [cloudOnlyLocal, setCloudOnlyLocal] = useState(false)
  const [cloudPage, setCloudPage] = useState(1)
  const [cloudSelected, setCloudSelected] = useState<Set<string>>(new Set())
  const [cloudDeleting, setCloudDeleting] = useState(false)
  const [cloudWaking, setCloudWaking] = useState(false)
  // 统一电源状态：主机从离线变为在线时自动刷新云下载本地状态
  const { power, refreshPower } = usePowerStatus()
  const hostOffline = isHostOffline(power)
  const cloudHostOnline = !!power && !hostOffline && (power.monitoring ?? (power.enabled && !!power.checkHost))
  const cloudOfflineRef = useRef(false)
  cloudOfflineRef.current = !!cloudOffline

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

  async function loadCloudLocal(refresh = false) {
    setCloudLoading(true)
    setCloudError('')
    try {
      const r = await get<CloudLocalRes>(`/api/d115/cloud-local${refresh ? '?refresh=1' : ''}`)
      // Windows 媒体主机离线：后端快速返回明确状态，展示离线提示与唤醒入口（不再等待本地目录枚举）
      if (r?.hostOffline) {
        setCloudOffline(r)
        setCloudData(null)
        setCloudSelected(new Set())
        return
      }
      setCloudOffline(null)
      if (!r?.ok) throw new Error(r?.msg || '加载云下载状态失败')
      setCloudData(r)
      setCloudSelected((prev) => {
        const valid = new Set((r.items || []).filter((x) => x.localExists).map((x) => x.key))
        const next = new Set<string>()
        prev.forEach((k) => { if (valid.has(k)) next.add(k) })
        return next
      })
    } catch (e) {
      setCloudError((e as Error).message)
    } finally {
      setCloudLoading(false)
    }
  }

  async function wakeCloudHost() {
    setCloudWaking(true)
    setCloudError('')
    setCloudNotice('')
    try {
      const r = await wakePowerHost()
      setCloudNotice(r?.message || '已发送开机魔术包，主机上线后会自动刷新')
      void refreshPower(true)
    } catch (e) {
      setCloudError(`唤醒失败：${(e as Error).message}`)
    } finally {
      setCloudWaking(false)
    }
  }

  function toggleCloudSelect(t: CloudLocalTask) {
    if (!t.localExists) return
    setCloudSelected((prev) => {
      const next = new Set(prev)
      if (next.has(t.key)) next.delete(t.key)
      else next.add(t.key)
      return next
    })
  }

  async function deleteCloudLocal() {
    const tasks = cloudItems.filter((t) => cloudSelected.has(t.key) && t.localExists)
    if (tasks.length === 0) return
    const entryMap = new Map<string, CloudLocalEntry>()
    for (const t of tasks) for (const e of t.localEntries) entryMap.set(e.path, e)
    const entries = [...entryMap.values()]
    const preview = entries.slice(0, 8).map((e) => `${e.isDir ? '📁 文件夹' : '📄 文件'}  ${e.name}`).join('\n') + (entries.length > 8 ? `\n……共 ${entries.length} 项` : '')
    const ok1 = await confirmDialog(
      `已选 ${tasks.length} 个云下载条目，将在本地删除 ${entries.length} 个文件/文件夹：\n\n${preview}`,
      { title: '删除本地云下载文件（第 1 次确认）', confirmText: '继续', cancelText: '取消', danger: true },
    )
    if (!ok1) return
    const ok2 = await confirmDialog(
      `此操作不可恢复（不进回收站），文件对应的 .115chrome 附属文件也会一并删除。\n\n本地目录：${(cloudData?.localDirs ?? []).join('、') || '—'}\n共 ${entries.length} 项\n\n确定永久删除？`,
      { title: '最后确认（第 2 次确认）', confirmText: '永久删除', cancelText: '取消', danger: true },
    )
    if (!ok2) return
    setCloudDeleting(true)
    setCloudError('')
    setCloudNotice('')
    try {
      const r = await post<{ ok: boolean; msg?: string; deleted?: string[]; failed?: { path: string; error: string }[] }>('/api/d115/cloud-local/delete', {
        keys: tasks.map((t) => t.key),
      })
      const deleted = r.deleted?.length ?? 0
      const failed = r.failed ?? []
      if (deleted > 0) {
        setCloudNotice(`已删除本地 ${deleted} 项${failed.length ? `，${failed.length} 项失败：${failed.slice(0, 3).map((f) => `${f.path}（${f.error}）`).join('；')}` : ''}`)
      } else {
        setCloudError(r.msg || '删除失败')
      }
      setCloudSelected(new Set())
      await loadCloudLocal(false)
    } catch (e) {
      setCloudError(`删除失败：${(e as Error).message}`)
    } finally {
      setCloudDeleting(false)
    }
  }

  useEffect(() => {
    void loadSession()
    void checkStatus()
    void loadExtInfo()
    void loadCloudLocal(false)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useEffect(() => {
    setCloudPage(1)
  }, [cloudQuery, cloudOnlyLocal, cloudData])

  // 主机上线后自动重新拉取云下载本地状态（仅在「离线 → 在线」边沿触发一次）
  useEffect(() => {
    if (cloudHostOnline && cloudOfflineRef.current) void loadCloudLocal(false)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [cloudHostOnline])

  const sessionValid = !!(session && session.cookie)
  const statusValid = !!(status && status.ok)

  const cloudItems = cloudData?.items ?? []
  const cloudHostBlocked = !!cloudOffline || hostOffline
  const cloudFiltered = cloudItems.filter((t) => {
    if (cloudOnlyLocal && !t.localExists) return false
    const q = cloudQuery.trim().toLowerCase()
    if (!q) return true
    if (t.name.toLowerCase().includes(q)) return true
    if (t.code && t.code.toLowerCase().includes(q)) return true
    return t.localEntries.some((e) => e.name.toLowerCase().includes(q))
  })
  const CLOUD_PAGE_SIZE = 50
  const cloudPageCount = Math.max(1, Math.ceil(cloudFiltered.length / CLOUD_PAGE_SIZE))
  const cloudCurPage = Math.min(cloudPage, cloudPageCount)
  const cloudPageItems = cloudFiltered.slice((cloudCurPage - 1) * CLOUD_PAGE_SIZE, cloudCurPage * CLOUD_PAGE_SIZE)
  const cloudFilteredSelectable = cloudFiltered.filter((t) => t.localExists)
  const cloudAllFilteredSelected = cloudFilteredSelectable.length > 0 && cloudFilteredSelectable.every((t) => cloudSelected.has(t.key))
  function toggleCloudSelectAll() {
    setCloudSelected((prev) => {
      const next = new Set(prev)
      if (cloudAllFilteredSelected) {
        cloudFilteredSelectable.forEach((t) => next.delete(t.key))
      } else {
        cloudFilteredSelectable.forEach((t) => next.add(t.key))
      }
      return next
    })
  }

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

      {/* ④ 云下载本地状态：判断 115 云下载任务哪些已下载到本地（顶层文件或文件夹），可勾选删除本地已存在项 */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>云下载本地状态（115 云下载 × 本地已下载）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-3">
          <p className="text-xs text-[var(--text-muted)]">
            列出 115 客户端「云下载」文件夹中展示的顶层条目（文件或文件夹），对照本地 115 下载目录（Download/115）顶层的文件 / 文件夹，在每个条目名称后面标注「本地已有 / 本地无」；勾选本地已有的条目可删除本地文件/文件夹（避免下次重复下载；删除需两次确认）。状态由服务端统一计算，server 与 client 看到的一致。
          </p>
          {cloudHostBlocked && (
            <div className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-[color-mix(in_srgb,var(--warn)_35%,transparent)] bg-[color-mix(in_srgb,var(--warn)_10%,transparent)] px-4 py-3">
              <p className="min-w-0 text-xs text-[var(--warn)]">
                <b>{cloudOffline?.hostName || power?.name || 'Windows 主机'} 离线</b>
                {cloudOffline?.msg
                  ? `：${cloudOffline.msg}`
                  : `：${hostOfflineText(power)}，无法读取本地云下载目录，暂时不能判断本地是否已有；主机上线后会自动刷新。`}
              </p>
              <div className="flex shrink-0 items-center gap-2">
                {(cloudOffline?.wakeConfigured ?? power?.wakeConfigured) && (
                  <Button size="sm" onClick={() => void wakeCloudHost()} disabled={cloudWaking}>
                    <Power size={14} /> {cloudWaking ? '发送中…' : '唤醒（WOL）'}
                  </Button>
                )}
                <Button variant="outline" size="sm" onClick={() => void refreshPower(true)}>
                  重新检测
                </Button>
              </div>
            </div>
          )}
          {cloudError && <p className="text-sm text-[var(--danger)]">{cloudError}</p>}
          {cloudNotice && <p className="text-sm text-[var(--success)]">{cloudNotice}</p>}
          {!cloudHostBlocked && (<>
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs text-[var(--text-muted)]">
            <span>
              本地云下载目录：
              {cloudData?.localDirs?.length ? <code className="break-all">{cloudData.localDirs.join('、')}</code> : <span className="text-[var(--danger)]">未找到（各驱动器 Download/115）</span>}
            </span>
            <span>115 云下载文件夹条目 <b className="text-[var(--text)]">{cloudData?.totalItems ?? '—'}</b></span>
            <span>本地已有 <b className="text-[var(--success)]">{cloudData?.localMatched ?? '—'}</b></span>
            <span>本地顶层条目 <b className="text-[var(--text)]">{cloudData?.localEntryCount ?? '—'}</b></span>
            <Button variant="outline" size="sm" onClick={() => void loadCloudLocal(true)} disabled={cloudLoading}>
              {cloudLoading ? '刷新中…' : '刷新（重取 115 云下载文件夹）'}
            </Button>
          </div>
          {cloudData?.warning && <p className="text-xs text-[var(--warn)]">{cloudData.warning}</p>}
          <div className="flex flex-wrap items-center gap-2">
            <Input
              className="w-full sm:h-8 sm:w-56"
              placeholder="搜索条目名 / 番号 / 本地文件名"
              value={cloudQuery}
              onChange={(e) => setCloudQuery(e.target.value)}
            />
            <label className="flex cursor-pointer items-center gap-1.5 text-xs text-[var(--text-muted)]">
              <input type="checkbox" className="h-3.5 w-3.5 accent-[var(--accent)]" checked={cloudOnlyLocal} onChange={(e) => setCloudOnlyLocal(e.target.checked)} />
              只看本地已有
            </label>
            <label className={cn('flex cursor-pointer select-none items-center gap-1.5 text-xs', cloudFilteredSelectable.length === 0 ? 'cursor-default text-[var(--text-muted)] opacity-50' : 'text-[var(--text-muted)]')}>
              <input
                type="checkbox"
                className="h-3.5 w-3.5 accent-[var(--accent)]"
                checked={cloudAllFilteredSelected}
                disabled={cloudFilteredSelectable.length === 0}
                onChange={toggleCloudSelectAll}
              />
              全选本地已有（当前筛选 {cloudFilteredSelectable.length} 个）
            </label>
            <span className="text-xs text-[var(--text-muted)]">已选 {cloudSelected.size} 项</span>
            {cloudSelected.size > 0 && (
              <Button variant="outline" size="sm" onClick={() => setCloudSelected(new Set())}>清空选择</Button>
            )}
            <Button variant="danger" size="sm" onClick={() => void deleteCloudLocal()} disabled={cloudSelected.size === 0 || cloudDeleting}>
              {cloudDeleting ? '删除中…' : `删除本地文件/文件夹（${cloudSelected.size}）`}
            </Button>
          </div>
          {cloudLoading && !cloudData ? (
            <p className="text-xs text-[var(--text-muted)]">加载中（首次会读取 115 云下载文件夹列表）…</p>
          ) : cloudPageItems.length === 0 ? (
            <p className="py-6 text-center text-xs text-[var(--text-muted)]">没有符合条件的条目</p>
          ) : (
            <div className="scroll-thin scroll-x max-h-[60vh] overflow-auto rounded-lg border border-[var(--border)] md:max-h-[560px]">
              <table className="w-full min-w-[720px] text-left text-xs">
                <thead className="sticky top-0 z-10 bg-[var(--bg-card)] text-[var(--text-muted)]">
                  <tr className="border-b border-[var(--border)]">
                    <th className="w-8 px-2 py-2"></th>
                    <th className="px-2 py-2">115 云下载文件夹条目（本地存在状态）</th>
                    <th className="px-2 py-2">大小</th>
                    <th className="px-2 py-2">添加时间</th>
                    <th className="px-2 py-2">本地匹配条目（顶层文件/文件夹）</th>
                  </tr>
                </thead>
                <tbody>
                  {cloudPageItems.map((t) => {
                    const checked = cloudSelected.has(t.key)
                    return (
                      <tr key={t.key} className="border-b border-[var(--border)]/60 hover:bg-[var(--bg-hover)]">
                        <td className="px-2 py-1.5 align-top">
                          <input
                            type="checkbox"
                            className="h-3.5 w-3.5 accent-[var(--accent)] disabled:opacity-30"
                            disabled={!t.localExists}
                            checked={checked}
                            onChange={() => toggleCloudSelect(t)}
                          />
                        </td>
                        <td className="max-w-[24rem] px-2 py-1.5 align-top">
                          <span className="mr-1" title={t.isDir ? '文件夹' : '文件'}>{t.isDir ? '📁' : '📄'}</span>
                          <span className="break-all text-[var(--text)]" title={t.name}>{t.name}</span>{' '}
                          {t.localExists ? (
                            <span className="ml-1 inline-flex items-center rounded-full border border-[color-mix(in_srgb,var(--success)_25%,transparent)] bg-[color-mix(in_srgb,var(--success)_15%,transparent)] px-1.5 py-0.5 text-[10px] font-medium text-[var(--success)]">本地已有</span>
                          ) : (
                            <span className="ml-1 inline-flex items-center rounded-full border border-[var(--border)] bg-[var(--bg-hover)] px-1.5 py-0.5 text-[10px] text-[var(--text-muted)]">本地无</span>
                          )}
                        </td>
                        <td className="whitespace-nowrap px-2 py-1.5 align-top text-[var(--text-muted)]">{t.sizeText || '—'}</td>
                        <td className="whitespace-nowrap px-2 py-1.5 align-top text-[var(--text-muted)]">{t.timeText || '—'}</td>
                        <td className="max-w-[22rem] px-2 py-1.5 align-top">
                          {t.localExists ? (
                            t.localEntries.map((e) => (
                              <div key={e.path} className="truncate text-[var(--text-muted)]" title={e.path}>
                                {e.isDir ? '📁' : '📄'} {e.name}
                              </div>
                            ))
                          ) : (
                            <span className="text-[var(--text-muted)]">—</span>
                          )}
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
          {cloudPageCount > 1 && (
            <div className="flex items-center justify-center gap-2">
              <Button variant="outline" size="sm" disabled={cloudCurPage <= 1} onClick={() => setCloudPage(cloudCurPage - 1)}>上一页</Button>
              <span className="px-2 text-xs text-[var(--text-muted)]">{cloudCurPage} / {cloudPageCount}（筛选后 {cloudFiltered.length} 条）</span>
              <Button variant="outline" size="sm" disabled={cloudCurPage >= cloudPageCount} onClick={() => setCloudPage(cloudCurPage + 1)}>下一页</Button>
            </div>
          )}
          </>)}
        </CardContent>
      </Card>
    </div>
  )
}
