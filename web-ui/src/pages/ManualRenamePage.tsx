import { useState } from 'react'
import { post } from '../api/client'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Cover } from '../components/Cover'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Label } from '../components/ui/label'
import { Spinner } from '../components/ui/spinner'

interface ListedFile {
  fullName: string
  name: string
  nameWithoutExt: string
  extension: string
  sizeFormatted: string
}
interface Candidate {
  code: string
  title: string
  cover: string
}

export function ManualRenamePage() {
  const [path, setPath] = useState('')
  const [files, setFiles] = useState<ListedFile[]>([])
  const [listing, setListing] = useState(false)
  const [error, setError] = useState('')

  const [selected, setSelected] = useState<ListedFile | null>(null)
  const [suggestedCode, setSuggestedCode] = useState('')
  const [hasSubtitle, setHasSubtitle] = useState(false)
  const [candidates, setCandidates] = useState<Candidate[]>([])
  const [matching, setMatching] = useState(false)

  const [finalName, setFinalName] = useState('')
  const [location, setLocation] = useState('')
  const [searchQuery, setSearchQuery] = useState('')
  const [searching, setSearching] = useState(false)
  const [saving, setSaving] = useState(false)
  const [saveMsg, setSaveMsg] = useState<{ ok: boolean; text: string } | null>(null)

  const [fixOpId, setFixOpId] = useState<string | null>(null)
  const [fixing, setFixing] = useState(false)

  async function onList() {
    if (!path) return
    setListing(true)
    setError('')
    setSelected(null)
    setCandidates([])
    setFixOpId(null)
    try {
      const res = await post<{ files: ListedFile[] }>('/api/manual-rename/list', { path })
      setFiles(res.files ?? [])
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setListing(false)
    }
  }

  async function onSelect(file: ListedFile) {
    setSelected(file)
    setMatching(true)
    setSaveMsg(null)
    setCandidates([])
    setSuggestedCode('')
    setHasSubtitle(false)
    setFinalName('')
    try {
      const res = await post<{ suggestedCode: string; hasSubtitle: boolean; candidates: Candidate[] }>(
        '/api/manual-rename/match',
        { path: file.fullName },
      )
      setSuggestedCode(res.suggestedCode ?? '')
      setHasSubtitle(!!res.hasSubtitle)
      setCandidates(res.candidates ?? [])
      setFinalName(res.hasSubtitle && res.suggestedCode ? `${res.suggestedCode}-C` : res.suggestedCode ?? '')
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setMatching(false)
    }
  }

  async function onSearch() {
    if (!searchQuery.trim()) return
    setSearching(true)
    setError('')
    try {
      const res = await post<{ candidates: Candidate[] }>('/api/manual-rename/search', {
        query: searchQuery.trim(),
      })
      setCandidates(res.candidates ?? [])
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSearching(false)
    }
  }

  async function onExecute() {
    if (!selected || !finalName.trim()) return
    setSaving(true)
    setSaveMsg(null)
    try {
      const res = await post<{ success: boolean; target?: string; error?: string }>(
        '/api/manual-rename/execute',
        { moveFile: selected.fullName, finalName: finalName.trim(), location },
      )
      if (res.success) {
        setSaveMsg({ ok: true, text: `已移动到 ${res.target}` })
        setFiles((prev) => prev.filter((f) => f.fullName !== selected.fullName))
        setSelected(null)
        setCandidates([])
        setFinalName('')
        setSuggestedCode('')
        setHasSubtitle(false)
      } else {
        setSaveMsg({ ok: false, text: res.error ?? '重命名失败' })
      }
    } catch (e) {
      setSaveMsg({ ok: false, text: (e as Error).message })
    } finally {
      setSaving(false)
    }
  }

  async function onFixCode() {
    if (!path) return
    setFixing(true)
    setFixOpId(null)
    setError('')
    try {
      const res = await post<{ opId: string }>('/api/manual-rename/fixcode', { path })
      setFixOpId(res.opId)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setFixing(false)
    }
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">手动重命名</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">逐个文件匹配番号并重命名</p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap gap-3 pt-5">
          <FolderPicker value={path} onChange={setPath} />
          <Button onClick={onList} disabled={listing || !path}>
            {listing ? '加载中...' : '加载文件'}
          </Button>
          <Button variant="outline" onClick={onFixCode} disabled={fixing || !path} title="为缺少番号前缀的文件补番号">
            {fixing ? '补番号中...' : '补番号'}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {fixOpId && (
        <div className="mt-4">
          <OperationProgress opId={fixOpId} />
        </div>
      )}

      <div className="mt-6 grid grid-cols-1 gap-6 lg:grid-cols-[1fr_1.2fr]">
        {/* File list */}
        <Card>
          <CardHeader>
            <CardTitle>文件列表（{files.length}）</CardTitle>
          </CardHeader>
          <CardContent className="max-h-[32rem] overflow-y-auto p-2">
            {files.length === 0 && (
              <p className="p-4 text-center text-sm text-[var(--text-muted)]">尚未加载文件</p>
            )}
            {files.map((f) => (
              <button
                key={f.fullName}
                type="button"
                onClick={() => onSelect(f)}
                className={`flex w-full items-center justify-between gap-2 rounded-lg px-3 py-2 text-left text-sm hover:bg-[var(--bg-hover)] ${
                  selected?.fullName === f.fullName ? 'bg-[var(--bg-hover)]' : ''
                }`}
              >
                <span className="truncate">{f.name}</span>
                <span className="shrink-0 text-xs text-[var(--text-muted)]">{f.sizeFormatted}</span>
              </button>
            ))}
          </CardContent>
        </Card>

        {/* Match panel */}
        <Card>
          <CardHeader>
            <CardTitle className="break-all">{selected ? `匹配：${selected.name}` : '选择一个文件'}</CardTitle>
          </CardHeader>
          <CardContent className="space-y-4">
            {matching && (
              <div className="flex justify-center py-4">
                <Spinner className="h-6 w-6" />
              </div>
            )}

            {selected && !matching && (
              <>
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <div>
                    <Label>新文件名（不含扩展名）</Label>
                    <Input
                      value={finalName}
                      onChange={(e) => setFinalName(e.target.value)}
                      placeholder="如 ABC-123"
                      className="mt-1"
                    />
                    {hasSubtitle && (
                      <p className="mt-1 text-xs text-[var(--warn)]">检测到中文字幕，建议以 -C 结尾</p>
                    )}
                  </div>
                  <div>
                    <Label>目标目录（留空使用默认重命名目录）</Label>
                    <Input
                      value={location}
                      onChange={(e) => setLocation(e.target.value)}
                      placeholder="留空 = 默认"
                      className="mt-1"
                    />
                  </div>
                </div>

                <div className="flex flex-wrap items-center gap-2">
                  <Button onClick={onExecute} disabled={saving || !finalName.trim()}>
                    {saving ? '移动中...' : '重命名并移动'}
                  </Button>
                  {saveMsg && (
                    <span className={`self-center text-sm ${saveMsg.ok ? 'text-[var(--success)]' : 'text-[var(--danger)]'}`}>
                      {saveMsg.text}
                    </span>
                  )}
                </div>

                <div>
                  <div className="flex gap-2">
                    <Input
                      value={searchQuery}
                      onChange={(e) => setSearchQuery(e.target.value)}
                      onKeyDown={(e) => { if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229) onSearch() }}
                      placeholder="手动搜索番号..."
                    />
                    <Button variant="secondary" onClick={onSearch} disabled={searching}>
                      {searching ? '搜索中...' : '搜索'}
                    </Button>
                  </div>
                  {suggestedCode && (
                    <p className="mt-2 text-xs text-[var(--text-muted)]">建议番号：{suggestedCode}</p>
                  )}
                </div>

                {candidates.length > 0 && (
                  <div className="grid max-h-72 grid-cols-2 gap-3 overflow-y-auto sm:grid-cols-3">
                    {candidates.map((c) => (
                      <button
                        key={`${c.code}-${c.title}`}
                        type="button"
                        onClick={() => setFinalName(hasSubtitle && c.code ? `${c.code}-C` : c.code)}
                        className={`overflow-hidden rounded-lg border text-left transition-colors ${
                          finalName === (hasSubtitle && c.code ? `${c.code}-C` : c.code)
                            ? 'border-[var(--accent)]'
                            : 'border-[var(--border)] hover:border-[var(--text-muted)]'
                        }`}
                      >
                        <Cover
                          url={c.cover}
                          localFile={selected && c.code && selected.name.toUpperCase().includes(c.code.toUpperCase()) ? selected.fullName : null}
                          promptText="需要补封面"
                          className="aspect-video w-full"
                        />
                        <div className="p-2">
                          <p className="truncate text-xs font-semibold text-[var(--accent)]">{c.code}</p>
                          <p className="line-clamp-2 text-xs text-[var(--text-muted)]">{c.title}</p>
                        </div>
                      </button>
                    ))}
                  </div>
                )}
              </>
            )}

            {!selected && !matching && (
              <p className="text-sm text-[var(--text-muted)]">在左侧列表点击文件进行匹配</p>
            )}
          </CardContent>
        </Card>
      </div>
    </div>
  )
}
