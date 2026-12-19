import { useEffect, useRef, useState } from 'react'
import { get, post, put } from '../api/client'
import { getDesktopNative } from '../lib/desktop'
import { copyText } from '../lib/clipboard'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Spinner } from '../components/ui/spinner'
import { CardHeader, CardTitle } from '../components/ui/card'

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

// /api/d115/files 返回的是 115 原始 JSON（Results.Text），条目字段见下
interface D115RawRow {
  n?: string
  m?: number // 1=目录 0=文件
  s?: number
  c?: string // 目录自身 id
  cid?: string
  pick_code?: string
  pc?: string // 115 原始 JSON 实际用的下载凭证字段
  te?: number
  tp?: number
}

// 115 原始 JSON 里下载凭证字段有两种写法：pick_code / pc，都兜底取
function rawPick(r: D115RawRow): string {
  return r.pick_code ?? r.pc ?? ''
}

interface SearchHit {
  name: string
  type: 'dir' | 'file'
  size: number
  sizeText: string
  path: string
  pickCode: string
}

interface OfflineTask {
  name: string
  type: 'dir' | 'file'
  size: number
  sizeText: string
  status?: number | null
  ecs?: number | null
  progress: number
  pickCode: string
  timeText: string
  raw: string
}

interface DownloadUrlRes {
  ok: boolean
  url?: string
  fileName?: string
  size?: number | null
  msg?: string
  errno?: number | null
}

function fmtTs(secs: number | null | undefined): string {
  if (!secs) return ''
  try {
    return new Date(secs * 1000).toLocaleString()
  } catch {
    return ''
  }
}

function fmtBytes(bytes: number): string {
  if (!bytes || bytes <= 0) return ''
  const gb = 1024 ** 3
  if (bytes >= gb) return (bytes / gb).toFixed(2) + ' GB'
  const mb = 1024 ** 2
  if (bytes >= mb) return (bytes / mb).toFixed(1) + ' MB'
  const kb = 1024
  if (bytes >= kb) return (bytes / kb).toFixed(0) + ' KB'
  return bytes + ' B'
}

export function D115Page() {
  // ── 会话状态 ──
  const [session, setSession] = useState<SessionInfo | null>(null)
  const [status, setStatus] = useState<StatusInfo | null>(null)
  const [statusLoading, setStatusLoading] = useState(false)

  // ── 网盘浏览 ──
  const [browseStack, setBrowseStack] = useState<{ cid: string; name: string }[]>([{ cid: '0', name: '根目录' }])
  const [browseRows, setBrowseRows] = useState<D115RawRow[]>([])
  const [browseError, setBrowseError] = useState('')
  const [browseLoading, setBrowseLoading] = useState(false)

  // ── 搜索 ──
  const [kw, setKw] = useState('')
  const [searchHits, setSearchHits] = useState<SearchHit[]>([])
  const [searching, setSearching] = useState(false)

  // ── 离线任务列表 ──
  const [tasks, setTasks] = useState<OfflineTask[]>([])
  const [tasksRaw, setTasksRaw] = useState('')
  const [tasksLoading, setTasksLoading] = useState(false)
  const [tasksError, setTasksError] = useState('')

  // ── 通用 ──
  const [busyPick, setBusyPick] = useState('')
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  // ── Chrome 扩展安装引导 ──
  const [extInfo, setExtInfo] = useState<{ available: boolean; path: string; chromePath: string; serverUrl?: string; steps: string[]; extensionPageUrl: string; cdpPort: number; defaultProfileDir: string } | null>(null)
  const [extBusy, setExtBusy] = useState('')
  const [extNotice, setExtNotice] = useState('')
  const [extError, setExtError] = useState('')
  const [preparedPath, setPreparedPath] = useState('')

  // ── 115 离线下载批量队列（扩展执行）──
  const [offlineUrls, setOfflineUrls] = useState('')
  const [offlineSubmitting, setOfflineSubmitting] = useState(false)
  const [offlineMsg, setOfflineMsg] = useState('')
  const [offlineQueue, setOfflineQueue] = useState<{ pending: number; processing: number; lastResult: { batchId: string; ok: boolean; msg: string; added: number; urlCount?: number } | null }>({ pending: 0, processing: 0, lastResult: null })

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

  // ── 文件多选下载 ──
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [batchBusy, setBatchBusy] = useState(false)
  // 切换浏览目录/搜索后清空选择
  useEffect(() => {
    setSelected(new Set())
  }, [browseRows])

  async function loadOfflineQueue() {
    try {
      const r = await get<{ ok: boolean; pending?: number; processing?: number; lastResult?: { batchId: string; ok: boolean; msg: string; added: number; urlCount?: number } | null }>('/api/d115/offline-add/status')
      if (r?.ok) setOfflineQueue({ pending: r.pending ?? 0, processing: r.processing ?? 0, lastResult: r.lastResult ?? null })
    } catch { /* ignore */ }
  }

  async function submitOfflineBatch() {
    const urls = offlineUrls.split(/\r?\n/).map((x) => x.trim()).filter(Boolean)
    if (urls.length === 0) { setOfflineMsg('请先输入至少一个磁力链接或 HTTP 链接'); return }
    setOfflineSubmitting(true)
    setOfflineMsg('')
    try {
      const r = await post<{ ok: boolean; batchId?: string; count?: number; pending?: number; msg?: string }>('/api/d115/offline-add/enqueue', { urls })
      if (!r.ok) throw new Error(r.msg || '入队失败')
      setOfflineMsg(`已入队批次 ${r.batchId}（${r.count} 个链接），等待 115 扩展处理…`)
      setOfflineUrls('')
      await loadOfflineQueue()
    } catch (e) {
      setOfflineMsg((e as Error).message)
    } finally {
      setOfflineSubmitting(false)
    }
  }

  async function clearOfflineQueue() {
    try {
      await post('/api/d115/offline-add/clear', {})
      setOfflineMsg('已清空待处理队列')
      await loadOfflineQueue()
    } catch (e) {
      setOfflineMsg((e as Error).message)
    }
  }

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

  async function loadFiles(cid: string) {
    setBrowseLoading(true)
    setBrowseError('')
    try {
      const raw = await get<{ state?: unknown; data?: D115RawRow[] }>(`/api/d115/files?cid=${encodeURIComponent(cid)}&limit=100`)
      if (raw && raw.data) {
        setBrowseRows(raw.data)
      } else {
        setBrowseRows([])
        setBrowseError('接口未返回 data（可能 115 会话失效，见「会话状态」）')
      }
    } catch (e) {
      setBrowseError((e as Error).message)
      setBrowseRows([])
    } finally {
      setBrowseLoading(false)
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
        setExtNotice(`已解压扩展文件夹：${res.path}（复制该路径，在 Chrome「加载已解压的扩展程序」中选择它）`)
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
        if (res.ok) setExtNotice(`已在客户端浏览器打开扩展程序页（chrome://extensions/）`)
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
    loadSession()
    checkStatus()
    loadFiles('0')
    loadTasks()
    loadExtInfo()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  function enterDir(row: D115RawRow) {
    const cid = row.c || row.cid || ''
    if (!cid) return
    const next = [...browseStack, { cid, name: row.n ?? '' }]
    setBrowseStack(next)
    loadFiles(cid)
  }

  function goBack() {
    if (browseStack.length <= 1) return
    const next = browseStack.slice(0, -1)
    setBrowseStack(next)
    loadFiles(next[next.length - 1].cid)
  }

  async function doSearch() {
    if (!kw.trim()) return
    setSearching(true)
    setError('')
    try {
      const res = await get<{ ok: boolean; results?: SearchHit[]; msg?: string }>(
        `/api/d115/search?kw=${encodeURIComponent(kw.trim())}&limit=500`,
      )
      if (res.ok && res.results) setSearchHits(res.results)
      else setError(res.msg || '搜索失败')
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSearching(false)
    }
  }

  async function downloadPick(pickCode: string, name: string) {
    if (!pickCode) return
    setBusyPick(pickCode)
    setError('')
    setNotice('')
    try {
      const res = await post<DownloadUrlRes>('/api/d115/download-url', { pickCode })
      if (res.ok && res.url) {
        // 直链由浏览器直接拉取：文件下载落在「打开这个网页」的那台机器
        window.open(res.url, '_blank')
        setNotice(`已在新标签页开始下载：${res.fileName || name}`)
      } else {
        setError(`取直链失败（${name}）：${res.msg || '无返回 url'}${res.errno ? ` (errno=${res.errno})` : ''}`)
      }
    } catch (e) {
      setError(`取直链异常（${name}）：${(e as Error).message}`)
    } finally {
      setBusyPick('')
    }
  }

  async function copyUrl(pickCode: string, name: string) {
    if (!pickCode) return
    try {
      const res = await post<DownloadUrlRes>('/api/d115/download-url', { pickCode })
      if (res.ok && res.url) {
        await navigator.clipboard.writeText(res.url)
        setNotice(`已复制直链：${name}`)
      } else {
        setError(`取直链失败（${name}）：${res.msg || '无返回 url'}`)
      }
    } catch (e) {
      setError(`取直链异常（${name}）：${(e as Error).message}`)
    }
  }

  // 行唯一键：文件用 pick（唯一），目录用 id:名字
  function rowKey(r: D115RawRow): string {
    return rawPick(r) || `${r.c || r.cid || ''}:${r.n || ''}`
  }

  function toggleRow(k: string) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(k)) next.delete(k)
      else next.add(k)
      return next
    })
  }

  function toggleSelectAll() {
    setSelected((prev) => {
      const fileKeys = browseRows.filter((r) => r.m !== 1 && (r.s ?? 0) > 0).map(rowKey)
      const allOn = fileKeys.every((k) => prev.has(k))
      const next = new Set(prev)
      for (const k of fileKeys) {
        if (allOn) next.delete(k)
        else next.add(k)
      }
      return next
    })
  }

  // 批量下载选中的文件：逐个取直链并开新标签（落到「打开本页的这台机器」）
  async function downloadSelected() {
    const rows = browseRows
      .filter((r) => r.m !== 1 && (r.s ?? 0) > 0 && selected.has(rowKey(r)))
      .map((r) => ({ pick: rawPick(r), name: r.n ?? '' }))
      .filter((r) => r.pick)
    if (rows.length === 0) return
    setBatchBusy(true)
    setError('')
    setNotice('')
    let ok = 0
    for (const r of rows) {
      try {
        const res = await post<DownloadUrlRes>('/api/d115/download-url', { pickCode: r.pick })
        if (res.ok && res.url) {
          window.open(res.url, '_blank')
          ok++
        }
      } catch {
        /* 单文件失败不中断批量 */
      }
      // 逐个开窗，留间隔避免弹出多个被浏览器拦截
      await new Promise((res) => setTimeout(res, 150))
    }
    setNotice(`已发起 ${ok}/${rows.length} 个文件下载${ok < rows.length ? '（部分失败，见「取直链」提示）' : ''}`)
    setSelected(new Set())
    setBatchBusy(false)
  }

  async function loadTasks() {
    setTasksLoading(true)
    setTasksError('')
    try {
      const res = await get<{ ok: boolean; tasks?: OfflineTask[]; raw?: string; msg?: string }>(
        '/api/d115/offline-tasks?cid=0&limit=100',
      )
      if (res.ok && res.tasks) setTasks(res.tasks)
      else {
        setTasks([])
        setTasksError(res.msg || '离线任务接口返回异常')
      }
      setTasksRaw((res as { raw?: string }).raw || '')
    } catch (e) {
      setTasksError((e as Error).message)
    } finally {
      setTasksLoading(false)
    }
  }

  const currentName = browseStack[browseStack.length - 1].name
  const sessionValid = !!(session && session.cookie)
  const statusValid = !!(status && status.ok)

  useEffect(() => {
    void loadOfflineQueue()
    const t = setInterval(() => { void loadOfflineQueue() }, 4000)
    return () => clearInterval(t)
  }, [])

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">115 网盘</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        通过共享登录态只读查看 115 网盘文件信息（浏览 / 搜索 / 离线任务列表 / 下载直链）。
        本版本不提供「添加 115 离线下载任务」功能；登录态由 Chrome 扩展自动上传或手动粘贴保存。
      </p>

      {/* 跨主机共享输入框：server / client 实时同步，用于跨主机复制磁力链接 */}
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

      {/* 会话状态 */}
      <Card className="mt-6">
        <CardContent className="pt-5">
          <div className="flex flex-wrap items-center gap-4 text-sm">
            <span>
              Redis 缓存会话：
              <b className={sessionValid ? 'text-[var(--success)]' : 'text-[var(--danger)]'}>
                {sessionValid ? '有' : '空'}
              </b>
              {session?.updatedAt ? `（上次写入 ${fmtTs(session.updatedAt)}）` : ''}
            </span>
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
            <span className="text-xs text-[var(--text-muted)]">
              提示：会话来自共享 Redis（由上方 Chrome 扩展自动上传，或在仪表盘 115 会话卡片手动粘贴保存）。
            </span>
          </div>
        </CardContent>
      </Card>

      {/* Chrome 扩展安装引导 */}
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

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {notice && <p className="mt-3 text-sm text-[var(--success)]">{notice}</p>}

      {/* 批量添加离线下载（由扩展在 115 页面执行） */}
      <Card className="mt-6">
        <CardHeader>
          <CardTitle>批量添加离线下载（扩展执行）</CardTitle>
        </CardHeader>
        <CardContent className="space-y-3">
          <p className="text-xs text-[var(--text-muted)]">
            每行一个磁力链接或 HTTP 链接；整个批次作为一条队列消息入队，由已安装的 115 Chrome 扩展在已登录的 115 云下载页中批量提交。
          </p>
          <textarea
            className="min-h-28 w-full rounded-lg border border-[var(--border)] bg-[var(--bg-input)] px-3 py-2 font-mono text-xs text-[var(--text)] shadow-[inset_0_1px_2px_rgb(0_0_0/0.25)] transition placeholder:text-[var(--text-muted)] focus:border-[var(--accent)] focus:ring-2 focus:ring-[var(--ring)]"
            placeholder={'magnet:?xt=urn:btih:...\nmagnet:?xt=urn:btih:...\nhttps://...'}
            value={offlineUrls}
            onChange={(e) => setOfflineUrls(e.target.value)}
          />
          <div className="flex flex-wrap items-center gap-2">
            <Button onClick={submitOfflineBatch} disabled={offlineSubmitting || !offlineUrls.trim()}>
              {offlineSubmitting ? '入队中…' : '批量添加到 115 离线下载'}
            </Button>
            <Button variant="outline" onClick={clearOfflineQueue} disabled={offlineQueue.pending === 0 && offlineQueue.processing === 0}>
              清空待处理队列
            </Button>
            <span className="text-xs text-[var(--text-muted)]">
              待处理 {offlineQueue.pending} 批 · 处理中 {offlineQueue.processing} 批
            </span>
          </div>
          {offlineMsg && <p className="text-xs text-[var(--text-muted)]">{offlineMsg}</p>}
          {offlineQueue.lastResult && (
            <p className={`text-xs ${offlineQueue.lastResult.ok ? 'text-[var(--success)]' : 'text-[var(--danger)]'}`}>
              最近结果：批次 {offlineQueue.lastResult.batchId}（{offlineQueue.lastResult.urlCount ?? 0} 个链接）· {offlineQueue.lastResult.ok ? '成功' : '失败'}{offlineQueue.lastResult.added > 0 ? ` · 新增 ${offlineQueue.lastResult.added} 个` : ''} · {offlineQueue.lastResult.msg}
            </p>
          )}
        </CardContent>
      </Card>

      {/* 离线任务列表（只读） */}
      <Card className="mt-6">
        <CardContent className="pt-5">
            <div className="flex items-center justify-between">
              <h2 className="text-base font-semibold">115 离线任务（只读）</h2>
              <Button variant="outline" size="sm" onClick={loadTasks} disabled={tasksLoading}>
                {tasksLoading ? '刷新中…' : '刷新'}
              </Button>
            </div>
            {tasksLoading && !tasks.length && (
              <div className="mt-4 flex items-center gap-2 text-sm text-[var(--text-muted)]">
                <Spinner className="h-4 w-4" /> 加载中…
              </div>
            )}
            {tasksError && <p className="mt-3 text-sm text-[var(--danger)]">{tasksError}</p>}
            {!tasksError && tasks.length > 0 && (
              <div className="scroll-thin mt-3 max-h-96 overflow-auto rounded-lg border border-[var(--border)]">
                <table className="w-full text-left text-sm">
                  <thead className="sticky top-0 bg-[var(--bg-card)]">
                    <tr className="text-[var(--text-muted)]">
                      <th className="px-3 py-2">名称</th>
                      <th className="px-3 py-2">大小</th>
                      <th className="px-3 py-2">状态 / 进度</th>
                      <th className="px-3 py-2">操作</th>
                    </tr>
                  </thead>
                  <tbody>
                    {tasks.map((t, i) => (
                      <tr key={i} className="border-t border-[var(--border)]">
                        <td className="max-w-[16rem] truncate px-3 py-2" title={t.name}>
                          {t.name}
                        </td>
                        <td className="px-3 py-2 text-[var(--text-muted)]">{t.sizeText || '—'}</td>
                        <td className="px-3 py-2 text-[var(--text-muted)]">
                          {t.progress > 0 ? `${t.progress}%` : '—'}
                          {t.status != null || t.ecs != null ? ` · status=${t.status ?? ''} ecs=${t.ecs ?? ''}` : ''}
                        </td>
                        <td className="px-3 py-2">
                          {t.type === 'file' && t.pickCode ? (
                            <div className="flex gap-1">
                              <Button size="sm" onClick={() => downloadPick(t.pickCode, t.name)} disabled={busyPick === t.pickCode}>
                                {busyPick === t.pickCode ? '获取中…' : '下载'}
                              </Button>
                              <Button variant="outline" size="sm" onClick={() => copyUrl(t.pickCode, t.name)}>
                                复制直链
                              </Button>
                            </div>
                          ) : (
                            <span className="text-xs text-[var(--text-muted)]">t.pickCode 为空则不可直接下载</span>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
            {tasksRaw && (
              <p className="mt-2 text-xs break-all text-[var(--text-muted)]">原始：{tasksRaw.slice(0, 300)}</p>
            )}
        </CardContent>
      </Card>

      {/* 网盘浏览 + 搜索 */}
      <Card className="mt-6">
        <CardContent className="pt-5">
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="text-base font-semibold">网盘文件（浏览 / 下载）</h2>
            <Button variant="outline" size="sm" onClick={goBack} disabled={browseStack.length <= 1}>
              ← 上级
            </Button>
            <label className="flex cursor-pointer select-none items-center gap-1.5 text-xs text-[var(--text-muted)]" title="勾选本页所有文件（目录不可直接下载）">
              <input
                type="checkbox"
                className="accent-[var(--accent)]"
                checked={browseRows.some((r) => r.m !== 1 && selected.has(rowKey(r)))}
                onChange={toggleSelectAll}
              />
              全选本页
            </label>
            {selected.size > 0 && (
              <>
                <Button size="sm" onClick={downloadSelected} disabled={batchBusy}>
                  {batchBusy ? '下载中…' : `下载选中 ${selected.size} 个`}
                </Button>
                <Button variant="ghost" size="sm" onClick={() => setSelected(new Set())}>
                  清除
                </Button>
              </>
            )}
          </div>
          <div className="mt-2 flex gap-1 text-xs text-[var(--text-muted)]">
            <span
              className="cursor-pointer hover:underline"
              onClick={() => {
                setBrowseStack([{ cid: '0', name: '根目录' }])
                loadFiles('0')
              }}
            >
              根目录
            </span>
            {browseStack.slice(1).map((s, i) => (
              <span key={i}>
                {' / '}
                <span className="cursor-pointer hover:underline" onClick={() => {
                  const idx = i + 1
                  const next = browseStack.slice(0, idx + 1)
                  setBrowseStack(next)
                  loadFiles(next[next.length - 1].cid)
                }}>
                  {s.name || '…'}
                </span>
              </span>
            ))}
          </div>

          <div className="mt-3 flex gap-2">
            <Input placeholder="在 115 全盘搜索（如番号、关键词）" value={kw} onChange={(e) => setKw(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229) doSearch() }} />
            <Button onClick={doSearch} disabled={searching || !kw.trim()}>
              {searching ? '搜索中…' : '搜索'}
            </Button>
          </div>

          {browseLoading && (
            <div className="mt-3 flex items-center gap-2 text-sm text-[var(--text-muted)]">
              <Spinner className="h-4 w-4" /> 加载中…
            </div>
          )}
          {browseError && <p className="mt-3 text-sm text-[var(--danger)]">{browseError}</p>}

          {searchHits.length > 0 && (
            <div className="mt-4">
              <div className="flex items-center justify-between">
                <h3 className="text-sm font-medium">搜索结果：{searchHits.length}</h3>
                <Button variant="outline" size="sm" onClick={() => setSearchHits([])}>
                  清除
                </Button>
              </div>
              <FilesTable
                rows={searchHits.map((h) => ({ name: h.name, sizeText: h.sizeText, isDir: h.type === 'dir', broken: h.type === 'file' && h.size <= 0, pick: h.pickCode, path: h.path }))}
                busyPick={busyPick}
                onDownload={downloadPick}
                onCopy={copyUrl}
                onEnter={(_path) => undefined}
              />
            </div>
          )}

          {!browseLoading && (
            <div className="mt-4">
              <h3 className="text-sm font-medium text-[var(--text-muted)]">当前目录：{currentName}</h3>
              {browseRows.length === 0 && !browseError && (
                <p className="mt-2 text-sm text-[var(--text-muted)]">该目录没有更多条目。</p>
              )}
              <FilesTable
                rows={browseRows.map((r) => ({
                  name: r.n ?? '',
                  sizeText: r.m === 0 ? fmtBytes(r.s ?? 0) : '',
                  isDir: r.m === 1,
                  broken: r.m === 0 && (r.s ?? 0) <= 0,
                  pick: rawPick(r),
                  path: '',
                  cid: r.c || r.cid || '',
                }))}
                busyPick={busyPick}
                onDownload={downloadPick}
                onCopy={copyUrl}
                selectedKeys={selected}
                onToggleRow={toggleRow}
                onEnter={(path) => {
                  const row = browseRows.find((r) => r.n === path || (r.c || r.cid) === path)
                  if (row) enterDir(row)
                }}
              />
            </div>
          )}
        </CardContent>
      </Card>
    </div>
  )
}

interface FilesTableRow {
  name: string
  sizeText: string
  isDir: boolean
  broken?: boolean // 0 字节/上传不完整：115 判无可下载内容
  pick: string
  path: string
  cid?: string
}

function FilesTable({
  rows,
  busyPick,
  onDownload,
  onCopy,
  onEnter,
  selectedKeys,
  onToggleRow,
}: {
  rows: FilesTableRow[]
  busyPick: string
  onDownload: (pick: string, name: string) => void
  onCopy: (pick: string, name: string) => void
  onEnter: (path: string) => void
  selectedKeys?: Set<string>
  onToggleRow?: (key: string) => void
}) {
  if (rows.length === 0) return null
  const selectable = !!onToggleRow
  return (
    <div className="scroll-thin mt-2 max-h-96 overflow-auto rounded-lg border border-[var(--border)]">
      <table className="w-full text-left text-sm">
        <thead className="sticky top-0 bg-[var(--bg-card)]">
          <tr className="text-[var(--text-muted)]">
            {selectable && <th className="w-8 px-2 py-2 text-center">选</th>}
            <th className="px-3 py-2">名称</th>
            <th className="px-3 py-2">大小</th>
            <th className="px-3 py-2">操作</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((r, i) => {
            const key = r.pick || r.name
            return (
              <tr key={i} className="border-t border-[var(--border)]">
                {selectable && (
                  <td className="px-2 py-2 text-center">
                    <input
                      type="checkbox"
                      className="accent-[var(--accent)]"
                      disabled={r.isDir || r.broken}
                      checked={!!selectedKeys && selectedKeys.has(key)}
                      onChange={() => onToggleRow && onToggleRow(key)}
                      title={r.isDir ? '目录请进入后勾选文件下载' : '选择以批量下载'}
                    />
                  </td>
                )}
                <td className="max-w-[24rem] truncate px-3 py-2" title={r.broken ? `${r.name}（115 判定上传不完整，无可下载内容）` : r.path || r.name}>
                  {r.isDir ? '📁 ' : ''}
                  <span
                    className={r.isDir ? 'cursor-pointer text-[var(--accent)] hover:underline' : ''}
                    onClick={() => r.isDir && onEnter(r.path || r.cid || '')}
                  >
                    {r.name}
                  </span>
                  {r.broken ? <span className="ml-1.5 rounded bg-red-500/10 px-1 py-px text-[10px] font-medium text-red-500">上传不完整</span> : null}
                </td>
                <td className="px-3 py-2 text-[var(--text-muted)]">
                  {r.broken ? <span className="text-[var(--danger)]">残缺 (0 B)</span> : r.sizeText || '—'}
                </td>
                <td className="px-3 py-2">
                  {r.broken ? (
                    <span className="text-xs text-[var(--text-muted)]" title="115 判定该文件上传不完整，无法生成下载链接">
                      不可下载
                    </span>
                  ) : !r.isDir && r.pick ? (
                    <div className="flex gap-1">
                      <Button size="sm" onClick={() => onDownload(r.pick, r.name)} disabled={busyPick === r.pick}>
                        {busyPick === r.pick ? '获取中…' : '下载'}
                      </Button>
                      <Button variant="outline" size="sm" onClick={() => onCopy(r.pick, r.name)}>
                        复制直链
                      </Button>
                    </div>
                  ) : (
                    <span className="text-xs text-[var(--text-muted)]">—</span>
                  )}
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}