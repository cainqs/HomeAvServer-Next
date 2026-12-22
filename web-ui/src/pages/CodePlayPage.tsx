import { useState } from 'react'
import { ExternalLink, FolderInput, Heart, Play, SearchCode, Subtitles } from 'lucide-react'
import { post } from '../api/client'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Spinner } from '../components/ui/spinner'
import { addFavoriteCodes } from '../lib/favorites'
import { getMountPrefix, localPlayFailMessage, setMountPrefix, setMountRoot } from '../components/player/playLocal'
import { playLocalList, playSingleLocal, toClipboardPaths } from '../components/player/playPlaylist'
import { copyText } from '../lib/clipboard'
import { generateSubtitle } from '../lib/subtitle'
import { isChineseSubtitleName } from '../lib/chineseSubtitle'
import { ChinesePill } from '../components/ChinesePill'

interface Match {
  code: string
  file: string
}

export function CodePlayPage() {
  const [input, setInput] = useState('')
  const [matches, setMatches] = useState<Match[]>([])
  const [notFound, setNotFound] = useState<string[]>([])
  const [searching, setSearching] = useState(false)
  const [error, setError] = useState('')
  const [msg, setMsg] = useState('')
  // Mac/Linux 上 Windows 共享的挂载点前缀，例如 "/path/to/mnt"。
  // 留空：deep-link 会用默认猜测 "/Volumes/{drive}/{folder}/..."，多数情况不对。
  const [mountPrefix, setMountPrefixState] = useState<string>(getMountPrefix() ?? '')

  async function onFind() {
    const codes = input
      .split(/[\s,，;；]+/)
      .map((c) => c.trim())
      .filter(Boolean)
    if (codes.length === 0) return
    setSearching(true)
    setError('')
    setMsg('')
    try {
      const res = await post<{ matches: Match[]; notFound: string[]; mountPrefix?: string | null }>(
        '/api/codeplay/find',
        { codes },
      )
      setMatches(res.matches ?? [])
      setNotFound(res.notFound ?? [])
      // 首次查找时，若用户还没手动设置挂载点前缀，就用服务器返回的公共父目录自动补上，
      // 这样番号播放无需手动配置即可把 Windows 路径映射到本机挂载点。
      if (res.mountPrefix && !getMountPrefix()) {
        setMountPrefixState(res.mountPrefix)
        setMountPrefix(res.mountPrefix)
      }
      // 同一挂载根也用于 Windows 端反解盘符路径（PotPlayer 场景）。
      setMountRoot(res.mountPrefix)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSearching(false)
    }
  }

  async function onFavoriteAll() {
    const codes = input
      .split(/[\s,，;；]+/)
      .map((c) => c.trim())
      .filter(Boolean)
    if (codes.length === 0) return
    setError('')
    setMsg('')
    try {
      const added = await addFavoriteCodes(codes)
      setMsg(`已把 ${added.length} 个番号加入收藏：${added.join('、')}`)
    } catch (e) {
      setError(`添加收藏失败：${(e as Error).message}`)
    }
  }

  async function onPlayAllLocal() {
    if (matches.length === 0) return
    const list = matches.map((m) => m.file)
    // 多选：走后端生成 .m3u，IINA/PotPlayer 精确按选中清单播放（不再把整个同目录塞进播放列表）。
    if (list.length > 1) {
      const ok = await playLocalList(list)
      if (ok) {
        setMsg(`已按选中顺序打开本地播放器（${list.length} 个）`)
        return
      }
    }
    const ok = await playSingleLocal(list[0])
    if (list.length > 1) {
      const rest = toClipboardPaths(list.slice(1)).join('\n')
      copyText(rest)
      setMsg(`已在本地打开第 1 个，剩余 ${list.length - 1} 个路径已复制到剪贴板${ok ? '' : `（${localPlayFailMessage()}）`}`)
    } else {
      setMsg(ok ? '已在本地打开播放器' : localPlayFailMessage())
    }
  }

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">番号播放</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">输入番号（可多个，换行/逗号分隔），查找本地文件并在当前电脑打开</p>

      <Card className="mt-6">
        <CardContent className="space-y-3 pt-5">
          <div className="flex flex-wrap items-center gap-2 text-xs text-[var(--text-muted)]">
            <FolderInput size={14} className="shrink-0" />
            <span>本机挂载点前缀（Mac/Linux 把 Windows 盘符挂到的目录）</span>
          </div>
          <div className="flex flex-wrap gap-2">
            <Input
              className="min-w-0 flex-1 sm:min-w-60"
              value={mountPrefix}
              onChange={(e) => {
                const v = e.target.value
                setMountPrefixState(v)
                setMountPrefix(v)
              }}
              placeholder="/path/to/mnt（留空 = 不转换）"
              title="例如把 O:\Keep\file.mkv 映射到 /path/to/mnt/O/Keep/file.mkv"
            />
            <Button
              variant="ghost"
              size="md"
              onClick={() => {
                setMountPrefixState('')
                setMountPrefix(null)
              }}
            >
              清空
            </Button>
          </div>
          {mountPrefix && (
            <p className="text-xs text-[var(--text-muted)]">
              服务器返回的 <code className="rounded bg-[var(--bg-hover)] px-1">O:\Keep\file.mkv</code> 将映射为{' '}
              <code className="rounded bg-[var(--bg-hover)] px-1">
                {mountPrefix}/O/Keep/file.mkv
              </code>
            </p>
          )}
          <div className="border-t border-[var(--border)] pt-3">
            <div className="flex flex-wrap items-center gap-2 text-xs text-[var(--text-muted)]">
              <SearchCode size={14} />
              <span>输入番号（可多个，换行/逗号分隔）</span>
            </div>
            <textarea
              className="mt-2 min-h-24 w-full rounded-lg border border-[var(--border)] bg-[var(--bg-input)] px-3 py-2 text-sm text-[var(--text)] shadow-[inset_0_1px_2px_rgb(0_0_0/0.25)] transition placeholder:text-[var(--text-muted)] focus:border-[var(--accent)] focus:ring-2 focus:ring-[var(--ring)]"
              placeholder={'ABC-123\nDEF-456'}
              value={input}
              onChange={(e) => setInput(e.target.value)}
            />
          </div>
          <div className="flex flex-wrap gap-2">
            <Button onClick={onFind} disabled={searching || !input.trim()}>
              <SearchCode size={15} />
              {searching ? '查找中...' : '查找'}
            </Button>
            <Button
              variant="secondary"
              onClick={onPlayAllLocal}
              disabled={matches.length === 0}
            >
              <Play size={15} /> 本地播放全部
            </Button>
            <Button
              variant="outline"
              onClick={() => void onFavoriteAll()}
              disabled={!input.trim()}
              title="把输入框里的所有番号都加入「收藏」（统一小写带连字符保存，如 vdd-100）"
            >
              <Heart size={15} /> 全部添加收藏
            </Button>
          </div>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className="mt-3 text-sm text-[var(--text)]">{msg}</p>}
      {searching && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {matches.length > 0 && (
        <div className="scroll-x mt-4 overflow-x-auto rounded-lg border border-[var(--border)]">
          <table className="w-full min-w-[640px] text-sm">
            <thead className="bg-[var(--bg-hover)] text-left text-xs text-[var(--text-muted)]">
              <tr>
                <th className="px-3 py-2">番号</th>
                <th className="px-3 py-2">文件</th>
                <th className="px-3 py-2 text-right">操作</th>
              </tr>
            </thead>
            <tbody>
              {matches.map((m) => (
                <tr
                  key={m.code}
                  className="cursor-pointer border-t border-[var(--border)] hover:bg-[var(--bg-hover)]"
                  onDoubleClick={() => void playSingleLocal(m.file)}
                >
                  <td className="px-3 py-2 font-semibold text-[var(--accent)]">
                    <div className="flex items-center gap-1.5">
                      <span>{m.code}</span>
                      {isChineseSubtitleName(m.file) && <ChinesePill />}
                    </div>
                  </td>
                  <td className="max-w-0 truncate px-3 py-2 text-[var(--text-muted)]">{m.file}</td>
                  <td className="px-3 py-2 text-right">
                    <div className="flex justify-end gap-1">
                      <Button size="sm" onClick={() => void playSingleLocal(m.file)}>
                        <ExternalLink size={14} /> 本地播放
                      </Button>
                      <Button size="sm" variant="outline" onClick={() => void generateSubtitle(m.file)} title="提交到字幕生成任务">
                        <Subtitles size={14} /> 生成字幕
                      </Button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {notFound.length > 0 && (
        <p className="mt-3 text-sm text-[var(--warn)]">未找到本地文件：{notFound.join('、')}</p>
      )}
    </div>
  )
}
