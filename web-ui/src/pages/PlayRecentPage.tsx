import { useState } from 'react'
import { ExternalLink, Play, RotateCcw, Subtitles, Trash2 } from 'lucide-react'
import { post } from '../api/client'
import { FolderPicker } from '../components/FolderPicker'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { localPlayFailMessage, setMountRoot } from '../components/player/playLocal'
import { playLocalList, playSingleLocal, toClipboardPaths } from '../components/player/playPlaylist'
import { useHotkeys } from '../lib/useHotkeys'
import { useFileControlEnabled } from '../lib/fileControl'
import { copyText } from '../lib/clipboard'
import { generateSubtitle } from '../lib/subtitle'
import { isChineseSubtitleName } from '../lib/chineseSubtitle'
import { ChinesePill } from '../components/ChinesePill'

interface RecentFile {
  fullName: string
  name: string
  folder: string
  size: number
  sizeFormatted: string
  lastWrite: string
  playCount: number
}

export function PlayRecentPage() {
  const fileControl = useFileControlEnabled()
  const [path, setPath] = useState('')
  const [files, setFiles] = useState<RecentFile[]>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [msg, setMsg] = useState('')
  const [selected, setSelected] = useState<Set<string>>(new Set())
  // Shift 连续选择的起点；普通单击和 Ctrl 散选会更新 anchor。
  const [anchor, setAnchor] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  async function onLoad() {
    if (!path) return
    setLoading(true)
    setError('')
    setMsg('')
    setSelected(new Set())
    setAnchor(null)
    try {
      const res = await post<{ total: number; files: RecentFile[]; mountRoot?: string | null }>(
        '/api/playrecent/list',
        { path },
      )
      setFiles(res.files ?? [])
      setMountRoot(res.mountRoot)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }

  function toggle(fullName: string) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(fullName)) next.delete(fullName)
      else next.add(fullName)
      return next
    })
  }

  // 普通 / Shift / Ctrl 区分处理
  function handleRowClick(target: string, e: React.MouseEvent) {
    if (e.shiftKey && anchor) {
      const a = files.findIndex((f) => f.fullName === anchor)
      const b = files.findIndex((f) => f.fullName === target)
      if (a >= 0 && b >= 0) {
        const [lo, hi] = a < b ? [a, b] : [b, a]
        setSelected((prev) => {
          const next = new Set(prev)
          for (let i = lo; i <= hi; i++) next.add(files[i].fullName)
          return next
        })
      }
    } else if (e.ctrlKey || e.metaKey) {
      toggle(target)
      setAnchor(target)
    } else {
      setSelected(new Set([target]))
      setAnchor(target)
    }
  }

  function selectedList(): string[] {
    const list = files.filter((f) => selected.has(f.fullName)).map((f) => f.fullName)
    return list.length > 0 ? list : files.map((f) => f.fullName)
  }

  // 播放范围与删除/重置一致：显式选中（≥1 个）按选中播放，一个都没选才播放整个列表。
  function playList(): string[] {
    if (selected.size > 0) {
      return files.filter((f) => selected.has(f.fullName)).map((f) => f.fullName)
    }
    return files.map((f) => f.fullName)
  }

  async function markPlayed(paths: string[]) {
    if (paths.length === 0) return
    const counts: Record<string, number> = {}
    await Promise.all(
      paths.map(async (fullName) => {
        const name = fullName.split(/[\\/]/).pop() || fullName
        try {
          const c = await post<number>('/api/PlayHistory', { fileName: name })
          if (typeof c === 'number') counts[fullName] = c
        } catch {
          /* 单个计数更新失败不阻断播放 */
        }
      }),
    )
    if (Object.keys(counts).length === 0) return
    setFiles((prev) =>
      prev.map((f) => {
        const c = counts[f.fullName]
        return typeof c === 'number' ? { ...f, playCount: c } : f
      }),
    )
  }

  async function playAndMark(paths: string[]) {
    if (paths.length === 0) return
    let ok: boolean
    if (paths.length > 1) {
      ok = await playLocalList(paths)
      if (ok) {
        setMsg(`已按选中顺序打开本地播放器（${paths.length} 个）`)
      } else {
        const firstOk = await playSingleLocal(paths[0])
        const rest = toClipboardPaths(paths.slice(1)).join('\n')
        copyText(rest)
        ok = firstOk
        setMsg(`已在本地打开第 1 个，剩余 ${paths.length - 1} 个路径已复制到剪贴板${firstOk ? '' : `（${localPlayFailMessage()}）`}`)
      }
    } else {
      ok = await playSingleLocal(paths[0])
      setMsg(ok ? '已在本地打开播放器' : localPlayFailMessage())
    }
    if (ok) await markPlayed(paths)
  }

  async function onPlay() {
    await playAndMark(playList())
  }

  async function onDelete() {
    const list = selectedList()
    if (list.length === 0) return
    setBusy(true)
    setMsg('')
    try {
      const res = await post<{ deleted: number; failed: string[] }>('/api/playrecent/delete', { files: list })
      setMsg(`已删除 ${res.deleted} 个文件${res.failed?.length ? `，失败 ${res.failed.length} 个` : ''}`)
      setFiles((prev) => prev.filter((f) => !selected.has(f.fullName)))
      setSelected(new Set())
      setAnchor(null)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setBusy(false)
    }
  }

  async function onReset() {
    const list = selectedList()
    if (list.length === 0) return
    setBusy(true)
    setMsg('')
    try {
      const res = await post<{ success: boolean }>('/api/playrecent/reset', { files: list })
      if (res.success) {
        const resetSet = new Set(list)
        setFiles((prev) => prev.map((f) => (resetSet.has(f.fullName) ? { ...f, playCount: 0 } : f)))
        setSelected(new Set())
        setAnchor(null)
      }
      setMsg(res.success ? `已重置 ${list.length} 个文件的播放次数` : '重置失败')
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setBusy(false)
    }
  }

  useHotkeys(
    {
      ' ': () => onPlay(),
      ...(fileControl ? { Delete: () => onDelete() } : {}),
      Backspace: () => onReset(),
    },
    files.length > 0,
  )

  const selArr = files.filter((f) => selected.has(f.fullName))

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">最近播放</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">
        最近修改的视频文件 · 单击选择 / Shift 连续 / Ctrl 散选 · 空格本地播放（有选中播放选中，未选中播放全部）{fileControl ? ' / Delete 删除' : ''} / Backspace 重置
      </p>

      <Card className="mt-6">
        <CardContent className="flex gap-3 pt-5">
          <FolderPicker value={path} onChange={setPath} />
          <Button onClick={onLoad} disabled={loading || !path}>
            {loading ? '加载中...' : '加载'}
          </Button>
          <Button variant="secondary" onClick={onPlay} disabled={files.length === 0}>
            <ExternalLink size={15} /> 本地播放
          </Button>
          {fileControl && (
            <Button variant="danger" onClick={onDelete} disabled={busy || files.length === 0}>
              <Trash2 size={15} /> 删除
            </Button>
          )}
          <Button variant="outline" onClick={onReset} disabled={busy || files.length === 0}>
            <RotateCcw size={15} /> 重置
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className="mt-3 text-sm text-[var(--text)]">{msg}</p>}
      {loading && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {files.length > 0 && (
        <div className="mt-4 overflow-x-auto rounded-lg border border-[var(--border)]">
          <table className="w-full table-fixed text-sm">
            <colgroup>
              <col className="w-[45%]" />
              <col className="w-[9%]" />
              <col className="w-[9%]" />
              <col className="w-[9%]" />
              <col className="w-[14%]" />
              <col className="w-[14%]" />
            </colgroup>
            <thead className="bg-[var(--bg-hover)] text-left text-xs text-[var(--text-muted)]">
              <tr>
                <th className="px-3 py-2">
                  <div className="flex items-center gap-2">
                    <span>文件</span>
                    <button
                      type="button"
                      className="rounded px-1.5 py-0.5 text-[11px] font-normal text-[var(--text-muted)] hover:bg-[var(--accent-soft)] hover:text-[var(--accent)]"
                      onClick={() => {
                        if (selected.size === files.length) {
                          setSelected(new Set())
                          setAnchor(null)
                        } else {
                          setSelected(new Set(files.map((f) => f.fullName)))
                        }
                      }}
                    >
                      {selected.size > 0 && selected.size === files.length ? '取消全选' : '全选'}
                    </button>
                  </div>
                </th>
                <th className="px-3 py-2">目录</th>
                <th className="px-3 py-2 text-right">大小</th>
                <th className="px-3 py-2 text-right">播放次数</th>
                <th className="px-3 py-2 text-right">修改时间</th>
                <th className="px-3 py-2 text-right">操作</th>
              </tr>
            </thead>
            <tbody>
              {files.map((f) => {
                const isSelected = selected.has(f.fullName)
                const played = f.playCount > 0
                const rowStyle: React.CSSProperties | undefined = played
                  ? {
                      backgroundColor: 'color-mix(in srgb, var(--accent) 16%, transparent)',
                      boxShadow: isSelected
                        ? 'inset 3px 0 0 var(--accent), inset 0 0 0 1px color-mix(in srgb, var(--accent) 55%, transparent)'
                        : 'inset 3px 0 0 var(--accent)',
                    }
                  : isSelected
                    ? { backgroundColor: 'color-mix(in srgb, var(--accent) 10%, transparent)' }
                    : undefined
                return (
                  <tr
                    key={f.fullName}
                    style={rowStyle}
                    onClick={(e) => handleRowClick(f.fullName, e)}
                    onDoubleClick={() => void playAndMark([f.fullName])}
                    className={[
                      'cursor-pointer border-t border-[var(--border)] transition-colors',
                      !played && !isSelected ? 'hover:bg-[var(--bg-hover)]' : '',
                    ].join(' ')}
                  >
                    <td className={['max-w-0 px-3 py-1.5', played ? 'font-semibold text-[var(--accent)]' : ''].join(' ')}>
                      <div className="flex min-w-0 items-center gap-1.5">
                        <span className="block truncate" title={f.name}>{f.name}</span>
                        {isChineseSubtitleName(f.fullName || f.name) && <ChinesePill />}
                      </div>
                    </td>
                    <td className="max-w-0 truncate px-3 py-1.5 text-[var(--text-muted)]">{f.folder}</td>
                    <td className="px-3 py-1.5 text-right">{f.sizeFormatted}</td>
                    <td className="px-3 py-1.5 text-right">
                      {played ? (
                        <span className="rounded bg-[var(--accent-solid)] px-1.5 py-0.5 text-xs font-semibold text-white">
                          {f.playCount}
                        </span>
                      ) : (
                        <span className="text-[var(--text-muted)]">0</span>
                      )}
                    </td>
                    <td className="px-3 py-1.5 text-right text-[var(--text-muted)]">{f.lastWrite}</td>
                    <td className="px-3 py-1.5 text-right">
                      <Button
                        size="sm"
                        variant="outline"
                        onClick={(e) => { e.stopPropagation(); void generateSubtitle(f.fullName) }}
                        onDoubleClick={(e) => e.stopPropagation()}
                        title="提交到字幕生成任务"
                      >
                        <Subtitles size={13} /> 生成字幕
                      </Button>
                    </td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        </div>
      )}
    </div>
  )
}
