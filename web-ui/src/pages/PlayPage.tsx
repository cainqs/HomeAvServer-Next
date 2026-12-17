import { useEffect, useMemo, useRef, useState } from 'react'
import { ChevronLeft, ChevronRight, ExternalLink, FilterX, Heart, List, RefreshCw, Search, Shuffle, Trash2, X } from 'lucide-react'
import { post } from '../api/client'
import { useOperation } from '../api/useOperation'
import { Cover } from '../components/Cover'
import { FavoriteButton } from '../components/FavoriteButton'
import { normalizeFavoriteCode, useFavorites } from '../lib/favorites'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Select } from '../components/ui/select'
import { Spinner } from '../components/ui/spinner'
import { usePlayer } from '../components/player/PlayerProvider'
import { localPlayFailMessage, setMountRoot } from '../components/player/playLocal'
import { buildPlaylist, playListLocal, playSingleLocal, toClipboardPaths } from '../components/player/playPlaylist'
import { deleteLocal, isLocalClient } from '../lib/localFileOps'
import { copyText } from '../lib/clipboard'
import { useHotkeys } from '../lib/useHotkeys'
import { confirmDialog } from '../lib/confirm'

interface PlayTabFile {
  filePath: string
  code: string
  title: string
  actors: string[] | null
  director: string
  publisher: string
  cover: string
}

// 番号系列前缀：取首个 "-" 之前的部分（如 ABF-177 → ABF）；无 "-" 则返回整体。
// 「番号的作品」筛选按系列前缀匹配，而不是精确到单部。
function codePrefix(code: string): string {
  const i = code.indexOf('-')
  return i > 0 ? code.slice(0, i) : code
}

// 封面网格每页条数（与桌面端 PlayTab 的 PlayPageSize=20 对齐）
const PLAY_PAGE_SIZE = 20

// 磁盘未挂载自愈：列表为空且检测到离线盘时，每 45s 自动重拉一次
const AUTO_RETRY_MS = 45000

export function PlayPage() {
  const { playLocal } = usePlayer()
  const [files, setFiles] = useState<PlayTabFile[]>([])
  const [actors, setActors] = useState<string[]>([])
  const [directors, setDirectors] = useState<string[]>([])
  const [publishers, setPublishers] = useState<string[]>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [msg, setMsg] = useState('')
  const [forceRefresh, setForceRefresh] = useState(false)
  const [query, setQuery] = useState('')
  const [filterActor, setFilterActor] = useState('')
  const [filterDirector, setFilterDirector] = useState('')
  const [filterPublisher, setFilterPublisher] = useState('')
  // 卡片「选择」的番号系列前缀筛选（无对应全局下拉，用 chip 清除）
  const [filterCode, setFilterCode] = useState('')
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [busy, setBusy] = useState(false)
  const [loadOpId, setLoadOpId] = useState<string | null>(null)
  // 加载完成后回调：用于 "随机25个" 一次性触发；onLoad 接受 afterLoad 回调，files 写入后调用
  const [afterLoadHook, setAfterLoadHook] = useState<(() => void) | null>(null)
  // 随机 25 抽到的 filePath 集合（视图层只展示这些）；null = 看全部
  const [randomPicks, setRandomPicks] = useState<Set<string> | null>(null)
  // 当前页（1 起）。每次视图数据（加载/筛选/随机）变化会重置回第 1 页
  const [page, setPage] = useState(1)
  // 只看喜爱（页面内临时勾选，不持久化）：展示与随机都只在喜爱范围内
  const [favoriteOnly, setFavoriteOnly] = useState(false)
  const { favorites } = useFavorites()

  // 磁盘自愈（挂载看门狗各自独立）：加载结果携带离线盘列表；
  // 「列表为空 + 有盘离线」→ 每 45s 静默重拉一次，盘挂上后自动恢复，无需人工强刷
  const loadingRef = useRef(false)
  const [drivesOffline, setDrivesOffline] = useState<string[]>([])
  const [autoRetrying, setAutoRetrying] = useState(false)
  const retryTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const onLoadRef = useRef(onLoad)
  useEffect(() => {
    onLoadRef.current = onLoad
  })
  // 卸载时清掉等待中的自动重试计时器
  useEffect(
    () => () => {
      if (retryTimerRef.current) clearTimeout(retryTimerRef.current)
    },
    []
  )

  const loadQuery = useOperation(loadOpId)
  const loadData = loadQuery.data
  const loadStatus = loadData?.status

  // 异步 op 完成：把 result 写入 state
  useEffect(() => {
    if (loadStatus !== 'done' || !loadData?.result) return
    if (!loading) return
    const r = loadData.result as {
      files: PlayTabFile[]
      actors: string[]
      directors: string[]
      publishers: string[]
      mountRoot?: string | null
      drivesOffline?: string[]
    }
    loadingRef.current = false
    setFiles(r.files ?? [])
    setActors(r.actors ?? [])
    setDirectors(r.directors ?? [])
    setPublishers(r.publishers ?? [])
    setMountRoot(r.mountRoot)
    setMsg(`已加载 ${r.files?.length ?? 0} 个文件`)
    setLoading(false)
    updateAutoRetry(r.files ?? [], r.drivesOffline)
    if (afterLoadHook) {
      afterLoadHook()
      setAfterLoadHook(null)
    }
  }, [loadStatus, loadData, loading, afterLoadHook])

  useEffect(() => {
    if (loadStatus !== 'error' || !loading) return
    loadingRef.current = false
    setError(loadData?.error ?? '加载失败')
    setLoading(false)
    setAutoRetrying(false)
    if (retryTimerRef.current) {
      clearTimeout(retryTimerRef.current)
      retryTimerRef.current = null
    }
  }, [loadStatus, loadData, loading])

  async function onLoad(afterLoad?: () => void, force?: boolean) {
    loadingRef.current = true
    setLoading(true)
    setError('')
    setMsg('')
    setSelected(new Set())
    setLoadOpId(null)
    if (afterLoad) setAfterLoadHook(() => afterLoad)
    const rf = force ?? forceRefresh
    try {
      const res = await post<
        | {
            files: PlayTabFile[]
            actors: string[]
            directors: string[]
            publishers: string[]
            mountRoot?: string | null
            drivesOffline?: string[]
            fromCache: true
          }
        | { opId: string; status: string }
      >('/api/playtab/load', { forceRefresh: rf })
      // 缓存命中：直接同步返回（无 opId 字段）
      if ('files' in res) {
        loadingRef.current = false
        setFiles(res.files ?? [])
        setActors(res.actors ?? [])
        setDirectors(res.directors ?? [])
        setPublishers(res.publishers ?? [])
        setMountRoot(res.mountRoot)
        setMsg(`已加载 ${res.files?.length ?? 0} 个文件（缓存）`)
        setLoading(false)
        updateAutoRetry(res.files ?? [], res.drivesOffline)
        if (afterLoad) {
          afterLoad()
          setAfterLoadHook(null)
        }
      } else {
        // 走异步 op 模式，开始轮询
        setLoadOpId(res.opId)
      }
    } catch (e) {
      loadingRef.current = false
      setError((e as Error).message)
      setLoading(false)
      setAutoRetrying(false)
      if (retryTimerRef.current) {
        clearTimeout(retryTimerRef.current)
        retryTimerRef.current = null
      }
      if (afterLoad) {
        setAfterLoadHook(null)
      }
    }
  }

  // 自动重试调度：清掉旧计时器，AUTO_RETRY_MS 后静默重拉一次
  // （forceRefresh=false；后端缓存为空会自动重扫）。上一轮还在进行中则顺延，不自相叠加。
  function scheduleRetry() {
    if (retryTimerRef.current) clearTimeout(retryTimerRef.current)
    retryTimerRef.current = setTimeout(() => {
      retryTimerRef.current = null
      if (loadingRef.current) {
        scheduleRetry()
        return
      }
      void onLoadRef.current?.(undefined, false)
    }, AUTO_RETRY_MS)
  }

  // 依据加载结果决定进入/退出自动重试：仅当「列表为空且存在离线盘」时才轮询；
  // 库本身为空（无离线盘）不反复打扰后端。
  function updateAutoRetry(files: PlayTabFile[], offline?: string[]) {
    const off = offline ?? []
    setDrivesOffline(off)
    const shouldRetry = files.length === 0 && off.length > 0
    setAutoRetrying(shouldRetry)
    if (shouldRetry) {
      scheduleRetry()
    } else if (retryTimerRef.current) {
      clearTimeout(retryTimerRef.current)
      retryTimerRef.current = null
    }
  }

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase()
    return files.filter((f) => {
      if (favoriteOnly && !favorites.has(normalizeFavoriteCode(f.code))) return false
      if (filterActor && !(f.actors ?? []).includes(filterActor)) return false
      if (filterDirector && f.director !== filterDirector) return false
      if (filterPublisher && f.publisher !== filterPublisher) return false
      if (filterCode && !f.code.toUpperCase().startsWith(filterCode.toUpperCase())) return false
      if (!q) return true
      const hay = `${f.code} ${f.title} ${(f.actors ?? []).join(' ')} ${f.director} ${f.publisher}`.toLowerCase()
      return hay.includes(q)
    })
  }, [files, query, filterActor, filterDirector, filterPublisher, filterCode, favoriteOnly, favorites])

  // 视图层最终显示的列表：randomPicks 非空时只展示那 25 个；否则展示筛选后
  const display = useMemo(() => {
    if (randomPicks) {
      const picks = randomPicks
      return files.filter((f) => picks.has(f.filePath))
    }
    return filtered
  }, [randomPicks, files, filtered])

  // 分页：视图每次变化回到第 1 页；一页 PLAY_PAGE_SIZE 个。
  // 注意只依赖 display 的身份变化（加载/筛选/随机），勾选 selected 变化不会翻回首页。
  useEffect(() => {
    setPage(1)
  }, [display])

  const totalPages = display.length > 0 ? Math.ceil(display.length / PLAY_PAGE_SIZE) : 1
  const currentPage = Math.max(1, Math.min(page, totalPages))
  const paged = display.slice((currentPage - 1) * PLAY_PAGE_SIZE, currentPage * PLAY_PAGE_SIZE)

  function toggle(filePath: string) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(filePath)) next.delete(filePath)
      else next.add(filePath)
      return next
    })
  }

  function selectedList(): string[] {
    // 显式选中（≥1 个）永远按选中播放，一个都没选才播放整个当前视图。
    // 不能用「display 过滤结果为空 → 回退播放全部」：选中后视图范围一变
    // （随机 25 / 筛选 / 搜索把选中项挤出当前视图），过滤结果为空会错误地把
    // 整个视图当播放列表——界面还显示「已选 N 个」，用户看到的就是「选中了却播放全部」。
    if (selected.size > 0) {
      return files.filter((f) => selected.has(f.filePath)).map((f) => f.filePath)
    }
    return display.map((f) => f.filePath)
  }

  async function onPlay() {
    const list = selectedList()
    if (list.length === 0) return
    // 多选：走后端生成 .m3u，IINA/PotPlayer 精确按选中清单播放（不再把整个同目录塞进播放列表）。
    if (list.length > 1) {
      const local = await playListLocal(list)
      if (local.handled) {
        setMsg(local.ok ? `已按选中顺序在本地播放（${list.length} 个）` : localPlayFailMessage())
        return
      }
      const target = await buildPlaylist(list)
      if (target) {
        const ok = playLocal(target.link)
        setMsg(ok
          ? `已按选中顺序创建播放列表并打开（${target.count} 个）`
          : localPlayFailMessage())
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

  // Fisher–Yates 抽 25 个；只有当前 filtered 列表为空时返回
  function pickRandom<T>(arr: T[], n: number): T[] {
    if (arr.length <= n) return arr.slice()
    const a = arr.slice()
    for (let i = a.length - 1; i > 0; i--) {
      const j = Math.floor(Math.random() * (i + 1))
      ;[a[i], a[j]] = [a[j], a[i]]
    }
    return a.slice(0, n)
  }

  // 从当前 files 抽 25：要求 files 已加载；只展示这 25 个，不自动选中
  // 勾选「只看喜爱」时只在喜爱范围内抽
  function doRandom25() {
    if (files.length === 0) {
      setMsg('文件库为空')
      return
    }
    const pool = favoriteOnly ? files.filter((f) => favorites.has(normalizeFavoriteCode(f.code))) : files
    if (pool.length === 0) {
      setMsg(favoriteOnly ? '喜爱范围内没有文件' : '文件库为空')
      return
    }
    const picks = pickRandom(pool, 25)
    const paths = new Set(picks.map((f) => f.filePath))
    setRandomPicks(paths)
    setQuery('')
    setFilterActor('')
    setFilterDirector('')
    setFilterPublisher('')
    setFilterCode('')
    setMsg(
      favoriteOnly
        ? `已从喜爱范围（${pool.length} 个）中随机抽取 ${picks.length} 个（未预选，可点击切换选中）`
        : `已从全部 ${pool.length} 个文件中随机抽取 ${picks.length} 个（未预选，可点击切换选中）`,
    )
  }

  // 随机 25：files 为空时自动先加载再抽，无需用户先点"加载卡片库"
  async function onRandom25() {
    if (files.length === 0) {
      setMsg('文件库未加载，正在加载全部文件…')
      await onLoad(() => doRandom25())
      return
    }
    doRandom25()
  }

  // 清除：还原所有筛选项（搜索/演员/导演/发行商/番号/随机视图/勾选），并重新加载卡片库刷新页面
  function onClear() {
    setQuery('')
    setFilterActor('')
    setFilterDirector('')
    setFilterPublisher('')
    setFilterCode('')
    setFavoriteOnly(false)
    setRandomPicks(null)
    setMsg('已清除全部筛选，正在刷新…')
    void onLoad()
  }

  // 卡片「选择」：替换式筛选——清空搜索/随机/其它筛选，仅保留本次选择的维度（保留已勾选的 selected）
  function applySelection(value: string) {
    const sep = value.indexOf(':')
    if (sep <= 0) return
    const kind = value.slice(0, sep)
    const val = value.slice(sep + 1)
    if (!val) return
    setQuery('')
    setRandomPicks(null)
    setFilterActor('')
    setFilterDirector('')
    setFilterPublisher('')
    setFilterCode('')
    if (kind === 'actor') setFilterActor(val)
    else if (kind === 'director') setFilterDirector(val)
    else if (kind === 'publisher') setFilterPublisher(val)
    else if (kind === 'code') setFilterCode(val)
    const label = kind === 'actor' ? '演员' : kind === 'director' ? '导演' : kind === 'publisher' ? '发行商' : '番号系列'
    setMsg(`已筛选：${label}「${val}」`)
  }

  async function onRefreshCover(file: string) {
    setMsg('')
    try {
      const res = await post<{ cover: string }>('/api/playtab/refresh-cover', { file })
      setFiles((prev) =>
        prev.map((f) => (f.filePath === file ? { ...f, cover: res.cover ?? f.cover } : f)),
      )
      setMsg('封面已刷新')
    } catch (e) {
      setMsg(`刷新封面失败：${(e as Error).message}`)
    }
  }

  async function onDelete(file: string) {
    if (!await confirmDialog('确定删除此本地文件？')) return
    try {
      if (isLocalClient()) {
        const r = await deleteLocal([file])
        if (r.failed.length === 0) {
          setFiles((prev) => prev.filter((f) => f.filePath !== file))
          setSelected((prev) => {
            const next = new Set(prev)
            next.delete(file)
            return next
          })
          setMsg('已在本机删除文件')
        } else {
          setMsg(`删除失败：${r.failed.join('；')}`)
        }
        return
      }
      const res = await post<{ success: boolean; error?: string }>('/api/playtab/delete', { file })
      if (res.success) {
        setFiles((prev) => prev.filter((f) => f.filePath !== file))
        setSelected((prev) => {
          const next = new Set(prev)
          next.delete(file)
          return next
        })
        setMsg('已删除文件')
      } else {
        setMsg(`删除失败：${res.error ?? ''}`)
      }
    } catch (e) {
      setMsg(`删除失败：${(e as Error).message}`)
    }
  }

  useHotkeys(
    {
      ' ': () => onPlay(),
    },
    files.length > 0,
  )

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">播放</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">视频卡片库 · 空格本地播放（有选中播放选中，未选中播放全部）</p>

      <Card className="mt-6">
        <CardContent className="flex flex-wrap items-center gap-2 pt-5">
          <Button onClick={() => onLoad()} disabled={loading}>
            <RefreshCw size={15} className={loading ? 'animate-spin' : ''} />
            {loading ? '加载中...' : '加载卡片库'}
          </Button>
          <label className="flex items-center gap-1.5 text-sm text-[var(--text-muted)]">
            <input
              type="checkbox"
              checked={forceRefresh}
              onChange={(e) => setForceRefresh(e.target.checked)}
              className="accent-[var(--accent)]"
            />
            强制刷新
          </label>
          <label
            className="flex items-center gap-1.5 text-sm text-[var(--text-muted)]"
            title="只看「喜爱」番号；展示、分页和随机 25 个都只在喜爱范围内"
          >
            <input
              type="checkbox"
              checked={favoriteOnly}
              onChange={(e) => {
                setFavoriteOnly(e.target.checked)
                setRandomPicks(null)
              }}
              className="accent-[var(--accent)]"
            />
            <Heart size={14} className={favoriteOnly ? 'fill-current text-red-500' : ''} />
            只看喜爱
          </label>
          <Button variant="outline" onClick={onClear} disabled={loading} title="还原所有筛选项并重新加载卡片库">
            <FilterX size={15} /> 清除
          </Button>
          <Button variant="secondary" onClick={onPlay} disabled={filtered.length === 0}>
            <ExternalLink size={15} /> 本地播放
          </Button>
          <Button
            variant="outline"
            onClick={onRandom25}
            disabled={loading}
            title="从全部已加载文件中随机抽 25 个；若文件未加载，会先触发加载再抽"
          >
            <Shuffle size={15} /> 随机 25 个
          </Button>
          {randomPicks && (
            <Button
              variant="ghost"
              onClick={() => setRandomPicks(null)}
              title="返回查看全部文件"
            >
              <List size={15} /> 查看全部
            </Button>
          )}
        </CardContent>
      </Card>

      <Card className="mt-4">
        <CardContent className="grid grid-cols-1 gap-2 pt-5 sm:grid-cols-2 lg:grid-cols-4">
          <div className="flex items-center gap-2">
            <Search size={14} className="shrink-0 text-[var(--text-muted)]" />
            <Input value={query} onChange={(e) => setQuery(e.target.value)} placeholder="搜索番号/标题/演员" />
          </div>
          <Select value={filterActor} onChange={(e) => setFilterActor(e.target.value)}>
            <option value="">全部演员</option>
            {actors.map((a) => (
              <option key={a} value={a}>
                {a}
              </option>
            ))}
          </Select>
          <Select value={filterDirector} onChange={(e) => setFilterDirector(e.target.value)}>
            <option value="">全部导演</option>
            {directors.map((d) => (
              <option key={d} value={d}>
                {d}
              </option>
            ))}
          </Select>
          <Select value={filterPublisher} onChange={(e) => setFilterPublisher(e.target.value)}>
            <option value="">全部发行商</option>
            {publishers.map((p) => (
              <option key={p} value={p}>
                {p}
              </option>
            ))}
          </Select>
        </CardContent>
      </Card>

      {filterCode && (
        <button
          type="button"
          onClick={() => setFilterCode('')}
          className="mt-3 inline-flex items-center gap-1 rounded-full bg-[var(--bg-hover)] px-3 py-1 text-xs text-[var(--text)] hover:bg-[var(--border)]"
          title="清除番号筛选"
        >
          番号筛选：{filterCode}
          <X size={11} className="text-[var(--text-muted)]" />
        </button>
      )}

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className="mt-3 text-sm text-[var(--text)]">{msg}</p>}
      {loadOpId && loading && (
        <div className="mt-4">
          <OperationProgress opId={loadOpId} onFinished={() => {}} />
        </div>
      )}
      {loading && !loadOpId && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {display.length > 0 && (
        <div className="mt-4 flex flex-wrap items-center justify-between gap-3">
          <p className="text-sm text-[var(--text-muted)]">
            {randomPicks ? `随机 ${display.length} 个：` : `共 ${display.length} 个`}
            （已选 {selected.size} 个）
          </p>
          <div className="flex items-center gap-2">
            <Button
              variant="outline"
              size="sm"
              disabled={currentPage <= 1}
              onClick={() => setPage(currentPage - 1)}
            >
              <ChevronLeft size={15} /> 上一页
            </Button>
            <span className="min-w-14 text-center text-xs text-[var(--text-muted)]">
              {currentPage}/{totalPages}
            </span>
            <Button
              variant="outline"
              size="sm"
              disabled={currentPage >= totalPages}
              onClick={() => setPage(currentPage + 1)}
            >
              下一页 <ChevronRight size={15} />
            </Button>
          </div>
        </div>
      )}

      <div className="mt-4 grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4">
        {paged.map((f) => (
          <div
            key={f.filePath}
            className={`group relative cursor-pointer overflow-hidden rounded-xl border bg-[var(--bg-card)] transition-colors ${
              selected.has(f.filePath) ? 'border-[var(--accent)]' : 'border-[var(--border)] hover:border-[var(--text-muted)]'
            }`}
            onClick={() => toggle(f.filePath)}
            onDoubleClick={() => void playSingleLocal(f.filePath)}
            title={f.title}
          >
            <div className="relative">
              <Cover url={f.cover} className="aspect-video w-full object-top" />
              <div className="absolute left-2 top-2">
                <FavoriteButton code={f.code} overlay />
              </div>
              {selected.has(f.filePath) && (
                <div className="absolute right-2 top-2 flex h-5 w-5 items-center justify-center rounded-full bg-[var(--accent)] text-[10px] font-bold text-white">
                  ✓
                </div>
              )}
            </div>
            <div className="p-2">
              {(f.actors && f.actors.length > 0) || f.director || f.publisher || f.code ? (
                <Select
                  defaultValue=""
                  onClick={(e) => e.stopPropagation()}
                  onDoubleClick={(e) => e.stopPropagation()}
                  onChange={(e) => {
                    const v = e.currentTarget.value
                    e.currentTarget.value = ''
                    if (v) applySelection(v)
                  }}
                  className="mt-1 h-6 px-1 text-[10px]"
                  title="按演员/导演/发行商/番号筛选当前页面"
                >
                  <option value="" disabled>
                    选择
                  </option>
                  {f.actors && f.actors.length > 0 && (
                    <optgroup label="演员的作品">
                      {f.actors.map((a) => (
                        <option key={a} value={`actor:${a}`}>
                          {a}
                        </option>
                      ))}
                    </optgroup>
                  )}
                  {f.director && (
                    <optgroup label="导演的作品">
                      <option value={`director:${f.director}`}>{f.director}</option>
                    </optgroup>
                  )}
                  {f.publisher && (
                    <optgroup label="发行商的作品">
                      <option value={`publisher:${f.publisher}`}>{f.publisher}</option>
                    </optgroup>
                  )}
                  {f.code && (
                    <optgroup label="番号的作品">
                      <option value={`code:${codePrefix(f.code)}`}>{codePrefix(f.code)}（同系列）</option>
                    </optgroup>
                  )}
                </Select>
              ) : null}
              <p className="truncate text-xs font-semibold text-[var(--accent)]">{f.code || '未识别'}</p>
              <p className="line-clamp-2 text-xs text-[var(--text-muted)]">{f.title}</p>
              {f.actors && f.actors.length > 0 && (
                <p className="mt-0.5 truncate text-[10px] text-[var(--text-muted)]">{f.actors.join(' / ')}</p>
              )}
            </div>
            <div className="absolute inset-x-0 bottom-0 hidden justify-center gap-1 bg-black/70 p-1.5 group-hover:flex">
              <button
                type="button"
                className="rounded bg-[var(--bg-hover)] px-2 py-0.5 text-[10px] text-[var(--text)] hover:bg-[var(--border)]"
                onClick={(e) => {
                  e.stopPropagation()
                  void playSingleLocal(f.filePath)
                }}
              >
                本地播放
              </button>
              <button
                type="button"
                className="rounded bg-[var(--bg-hover)] px-2 py-0.5 text-[10px] text-[var(--text)] hover:bg-[var(--border)]"
                onClick={(e) => {
                  e.stopPropagation()
                  onRefreshCover(f.filePath)
                }}
              >
                刷新封面
              </button>
              <button
                type="button"
                className="rounded bg-[var(--bg-hover)] px-2 py-0.5 text-[10px] text-[var(--danger)] hover:bg-[var(--border)]"
                onClick={(e) => {
                  e.stopPropagation()
                  onDelete(f.filePath)
                }}
              >
                <Trash2 size={11} />
              </button>
            </div>
          </div>
        ))}
      </div>

      {!loading && files.length === 0 && !error && (
        autoRetrying ? (
          <p className="mt-8 text-center text-sm text-[var(--accent)]">
            检测到 {drivesOffline.length} 个盘未挂载（{drivesOffline.join('、')}），等待自动重试…每 {AUTO_RETRY_MS / 1000} 秒自动刷新
          </p>
        ) : (
          <p className="mt-8 text-center text-sm text-[var(--text-muted)]">点击「加载卡片库」开始</p>
        )
      )}
    </div>
  )
}
