import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { ClipboardList, Globe, ListOrdered, Rocket } from 'lucide-react'
import { post } from '../../api/client'
import { Button } from '../../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../components/ui/card'
import { Input } from '../../components/ui/input'
import { Label } from '../../components/ui/label'
import { Select } from '../../components/ui/select'
import { Textarea } from '../../components/ui/textarea'

interface TabItem {
  source: string
  url: string
}

function classify(url: string): string | null {
  try {
    const u = new URL(url)
    if (u.protocol !== 'http:' && u.protocol !== 'https:') return null
    const host = u.hostname.toLowerCase().replace(/\.$/, '')
    if (host === 'javlibrary.com' || host.endsWith('.javlibrary.com')) return 'javlibrary'
    if (host === 'javbus.com' || host.endsWith('.javbus.com')) return 'javbus'
    return null
  } catch {
    return null
  }
}

export function CrawlerHome() {
  const navigate = useNavigate()
  const [source, setSource] = useState('javlibrary')
  const [pages, setPages] = useState('20')
  const [starting, setStarting] = useState(false)
  const [msg, setMsg] = useState('')
  const [error, setError] = useState('')
  const [urls, setUrls] = useState('')
  const [maxPages, setMaxPages] = useState('')
  const [importing, setImporting] = useState(false)
  const [importMsg, setImportMsg] = useState('')
  const [importError, setImportError] = useState('')
  const [fromChrome, setFromChrome] = useState(false)
  const [chromeMsg, setChromeMsg] = useState('')
  const [chromeError, setChromeError] = useState('')

  async function startFromChrome() {
    setFromChrome(true)
    setChromeError('')
    setChromeMsg('')
    try {
      const res = await post<{ taskId: number; taskName: string; message: string }>(
        '/api/tasks/crawl/tabs/from-chrome',
      )
      setChromeMsg(`已读取当前 Chrome 标签并创建任务：${res.taskName ?? res.message}`)
      setTimeout(() => navigate(`/crawler/tasks/${res.taskId}`), 800)
    } catch (e) {
      setChromeError((e as Error).message.includes('读取 Chrome')
        ? '读取失败：需要授予「自动化」权限控制 Google Chrome。请在系统设置→隐私与安全性→自动化中允许本服务控制 Google Chrome，或用下方粘贴 URL 方式导入。'
        : (e as Error).message)
    } finally {
      setFromChrome(false)
    }
  }

  async function startImport() {
    const lines = urls
      .split(/\r?\n/)
      .map((s) => s.trim())
      .filter(Boolean)
    if (lines.length === 0) {
      setImportError('请粘贴至少一个 javlibrary / javbus URL')
      return
    }
    let pageLimit: number | null = null
    if (maxPages.trim()) {
      const parsed = Number(maxPages)
      if (!Number.isInteger(parsed) || parsed < 1 || parsed > 2000) {
        setImportError('列表最高抓取页数必须是 1–2000 的整数；留空表示翻完所有页')
        return
      }
      pageLimit = parsed
    }
    const items: TabItem[] = []
    const skipped: string[] = []
    for (const u of lines) {
      const source = classify(u)
      if (source) items.push({ source, url: u })
      else skipped.push(u)
    }
    if (items.length === 0) {
      setImportError('没有可识别的 javlibrary / javbus 链接')
      return
    }
    setImporting(true)
    setImportError('')
    setImportMsg('')
    try {
      const res = await post<{ taskId: number; taskName: string; message: string }>('/api/tasks/crawl/tabs', {
        items,
        maxPages: pageLimit,
      })
      const skippedNote = skipped.length > 0 ? `（跳过 ${skipped.length} 条非目标链接）` : ''
      const pageNote = pageLimit == null ? '，列表页将翻到末页' : `，每个列表页最多 ${pageLimit} 页`
      setImportMsg(`已创建任务：${res.taskName ?? res.message}${skippedNote}${pageNote}`)
      setUrls('')
      setTimeout(() => navigate(`/crawler/tasks/${res.taskId}`), 800)
    } catch (e) {
      setImportError((e as Error).message)
    } finally {
      setImporting(false)
    }
  }

  async function startCrawl() {
    const p = parseInt(pages, 10)
    if (!p || p <= 0) {
      setError('请输入有效的页数')
      return
    }
    setStarting(true)
    setError('')
    setMsg('')
    try {
      const res = await post<{ taskName: string; message: string }>('/api/tasks/crawl/start', {
        source,
        pages: p,
      })
      setMsg(`已创建任务：${res.taskName ?? res.message}`)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setStarting(false)
    }
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">爬虫</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">抓取 javlibrary / javbus 影片元数据与磁力链接</p>

      <div className="mt-6 grid gap-4 md:grid-cols-2">
        <Card>
          <CardHeader>
            <CardTitle>任务列表</CardTitle>
          </CardHeader>
          <CardContent>
            <p className="text-sm text-[var(--text-muted)]">查看历史爬取任务、影片与磁力链接详情。</p>
            <Button className="mt-4" onClick={() => navigate('/crawler/tasks')}>
              <ListOrdered size={15} /> 进入任务列表
            </Button>
          </CardContent>
        </Card>

        <Card>
          <CardHeader>
            <CardTitle>发起爬取</CardTitle>
          </CardHeader>
          <CardContent className="space-y-4">
            <div className="space-y-1.5">
              <Label>来源</Label>
              <Select value={source} onChange={(e) => setSource(e.target.value)}>
                <option value="javlibrary">javlibrary</option>
                <option value="javbus">javbus</option>
              </Select>
            </div>
            <div className="space-y-1.5">
              <Label>页数</Label>
              <Input type="number" min={1} value={pages} onChange={(e) => setPages(e.target.value)} />
            </div>
            <Button onClick={startCrawl} disabled={starting} className="w-full">
              {starting ? (
                '创建中...'
              ) : (
                <>
                  <Rocket size={15} /> 开始爬取
                </>
              )}
            </Button>
            {msg && <p className="text-sm text-[var(--text)]">{msg}</p>}
            {error && <p className="text-sm text-[var(--danger)]">{error}</p>}
          </CardContent>
        </Card>

        <Card className="md:col-span-2">
          <CardHeader>
            <CardTitle>从 URL 创建任务</CardTitle>
          </CardHeader>
          <CardContent className="space-y-4">
            <p className="text-sm text-[var(--text-muted)]">
              一键读取当前 Chrome 打开的所有 javlibrary / javbus 标签页，按番号抓取磁力并创建任务。
            </p>
            <Button onClick={startFromChrome} disabled={fromChrome} className="w-full">
              {fromChrome ? (
                '读取中...'
              ) : (
                <>
                  <Globe size={15} /> 从当前 Chrome 标签导入
                </>
              )}
            </Button>
            {chromeMsg && <p className="text-sm text-[var(--text)]">{chromeMsg}</p>}
            {chromeError && <p className="text-sm text-[var(--danger)]">{chromeError}</p>}
            <div className="my-2 flex items-center gap-2 text-xs text-[var(--text-muted)]">
              <div className="h-px flex-1 bg-[var(--border)]" /> 或粘贴 URL（免授权兜底）<div className="h-px flex-1 bg-[var(--border)]" />
            </div>
            <p className="text-sm text-[var(--text-muted)]">
              每行粘贴一个 javlibrary.com / javbus.com 链接，按回车换行分隔。详情页会抓取该 AV；演员、系列、类型等列表页会从当前页开始逐页翻到末页。非目标域名或无效行会自动跳过，不影响其他链接。
            </p>
            <Textarea
              rows={6}
              placeholder={'https://www.javlibrary.com/cn/?v=...\nhttps://www.javlibrary.com/cn/vl_star.php?s=...\nhttps://www.javbus.com/ABF-411\nhttps://www.javbus.com/star/ws2'}
              value={urls}
              onChange={(e) => setUrls(e.target.value)}
            />
            <div className="max-w-xs space-y-1.5">
              <Label>每个列表页最多抓取页数（可选）</Label>
              <Input
                type="number"
                min={1}
                max={2000}
                placeholder="留空 = 翻完所有页"
                value={maxPages}
                onChange={(e) => setMaxPages(e.target.value)}
              />
              <p className="text-xs text-[var(--text-muted)]">仅对列表页生效；详情页始终只处理当前 AV。列表有数百页时建议填写上限。</p>
            </div>
            <Button onClick={startImport} disabled={importing} className="w-full">
              {importing ? (
                '创建中...'
              ) : (
                <>
                  <ClipboardList size={15} /> 从 URL 创建任务
                </>
              )}
            </Button>
            {importMsg && <p className="text-sm text-[var(--text)]">{importMsg}</p>}
            {importError && <p className="text-sm text-[var(--danger)]">{importError}</p>}
          </CardContent>
        </Card>
      </div>
    </div>
  )
}
