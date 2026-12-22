import { useEffect, useMemo, useRef, useState } from 'react'
import { ChevronLeft, ChevronRight, ExternalLink, FilterX, Heart, List, RefreshCw, Search, Shuffle, Sparkles, Subtitles, Trash2, X } from 'lucide-react'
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
import { localPlayFailMessage, setMountRoot } from '../components/player/playLocal'
import { playLocalList, playSingleLocal, toClipboardPaths } from '../components/player/playPlaylist'
import { copyText } from '../lib/clipboard'
import { useHotkeys } from '../lib/useHotkeys'
import { useFileControlEnabled } from '../lib/fileControl'
import { confirmDialog } from '../lib/confirm'
import { generateSubtitle } from '../lib/subtitle'
import { isChineseSubtitleName } from '../lib/chineseSubtitle'
import { ChinesePill } from '../components/ChinesePill'

interface PlayTabFile {
  filePath: string
  code: string
  title: string
  actors: string[] | null
  director: string
  publisher: string
  cover: string
  genres?: string[] | null
}


// 番号系列前缀：取首个 "-" 之前的部分（如 ABF-177 → ABF）；无 "-" 则返回整体。
// 「番号的作品」筛选按系列前缀匹配，而不是精确到单部。
function codePrefix(code: string): string {
  const i = code.indexOf('-')
  return i > 0 ? code.slice(0, i) : code
}

// 封面网格每页条数（与桌面端 PlayTab 的 PlayPageSize=20 对齐）
const PLAY_PAGE_SIZE = 20

function compareByCode(a: PlayTabFile, b: PlayTabFile): number {
  const ca = (a.code || '').trim()
  const cb = (b.code || '').trim()
  if (!ca && !cb) return a.filePath.localeCompare(b.filePath, undefined, { numeric: true, sensitivity: 'base' })
  if (!ca) return 1
  if (!cb) return -1
  const byCode = ca.localeCompare(cb, undefined, { numeric: true, sensitivity: 'base' })
  if (byCode !== 0) return byCode
  return a.filePath.localeCompare(b.filePath, undefined, { numeric: true, sensitivity: 'base' })
}

// 翻页后自动回到页面最上方（管理台滚动容器为 main；兼容窗口滚动）
function scrollPlayPageToTop() {
  requestAnimationFrame(() => {
    try {
      const main = document.querySelector('main')
      if (main) main.scrollTo({ top: 0, behavior: 'auto' })
      window.scrollTo({ top: 0, behavior: 'auto' })
    } catch { /* ignore */ }
  })
}

// 磁盘未挂载自愈：列表为空且检测到离线盘时，每 45s 自动重拉一次
const AUTO_RETRY_MS = 45000

export function PlayPage() {
  const fileControl = useFileControlEnabled()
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
  // 随机打乱后的全部文件顺序（filePath 数组，可翻页浏览全部）；null = 顺序查看全部
  const [randomOrder, setRandomOrder] = useState<string[] | null>(null)
  // 当前页（1 起）。每次视图数据（加载/筛选/随机）变化会重置回第 1 页
  const [page, setPage] = useState(1)
  // 只看收藏（页面内临时勾选，不持久化）：展示与随机都只在喜爱范围内
  const [favoriteOnly, setFavoriteOnly] = useState(false)
  // 仅中文：只看带中文字幕的版本（-C / [中文字幕]）；翻页/随机均只在中文范围内
  const [chineseOnly, setChineseOnly] = useState(false)
  // 猜我喜欢（实验性）：根据收藏偏好加权随机挑选 25 个，每次点击换一批
  const [guessOrder, setGuessOrder] = useState<string[] | null>(null)
  // 猜我喜欢历史（最多保存最近 3 批，用于 PageUp 返回上一批；PageDown/再换一批不记录前进历史）
  const [guessHistory, setGuessHistory] = useState<string[][]>([])
  const { favorites } = useFavorites()
  const filesRef = useRef<PlayTabFile[]>([])
  useEffect(() => {
    filesRef.current = files
  }, [files])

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
    filesRef.current = r.files ?? []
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

  // 进入播放页时仅尝试读取已有缓存：有数据直接显示；无缓存时保持空列表，等用户点击「加载卡片库」
  useEffect(() => {
    let cancelled = false
    void (async () => {
      try {
        const res = await post<
          | {
              files?: PlayTabFile[]
              actors?: string[]
              directors?: string[]
              publishers?: string[]
              mountRoot?: string | null
              fromCache?: boolean
              cacheMiss?: boolean
            }
          | { opId: string; status: string }
        >('/api/playtab/load', { forceRefresh: false, cacheOnly: true })
        if (cancelled || !('files' in res)) return
        const list = res.files ?? []
        if (list.length === 0) return // 无缓存：等待用户点击加载
        filesRef.current = list
        setFiles(list)
        setActors(res.actors ?? [])
        setDirectors(res.directors ?? [])
        setPublishers(res.publishers ?? [])
        setMountRoot(res.mountRoot)
        setMsg(`已加载 ${list.length} 个文件（缓存）`)
      } catch { /* 忽略：交给用户手动加载 */ }
    })()
    return () => { cancelled = true }
  }, [])

  async function onLoad(afterLoad?: () => void, force?: boolean) {
    loadingRef.current = true
    setLoading(true)
    setError('')
    setMsg('')
    setPage(1)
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
        filesRef.current = res.files ?? []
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
      if (chineseOnly && !isChineseSubtitleName(f.filePath)) return false
      if (filterActor && !(f.actors ?? []).includes(filterActor)) return false
      if (filterDirector && f.director !== filterDirector) return false
      if (filterPublisher && f.publisher !== filterPublisher) return false
      if (filterCode && !f.code.toUpperCase().startsWith(filterCode.toUpperCase())) return false
      if (!q) return true
      const hay = `${f.code} ${f.title} ${(f.actors ?? []).join(' ')} ${f.director} ${f.publisher}`.toLowerCase()
      return hay.includes(q)
    }).sort(compareByCode)
  }, [files, query, filterActor, filterDirector, filterPublisher, filterCode, favoriteOnly, chineseOnly, favorites])

  // 随机模式列表：只依赖打乱顺序和文件库，不受筛选/收藏后台刷新影响（避免翻页时被重置回第 1 页）
  const shuffledDisplay = useMemo(() => {
    if (!randomOrder) return null
    const byPath = new Map(files.map((f) => [f.filePath, f]))
    return randomOrder.map((path) => byPath.get(path)).filter(Boolean) as PlayTabFile[]
  }, [randomOrder, files])

  // 猜我喜欢视图：按生成的 25 个 filePath 顺序展示
  const guessDisplay = useMemo(() => {
    if (!guessOrder) return null
    const byPath = new Map(files.map((f) => [f.filePath, f]))
    return guessOrder.map((path) => byPath.get(path)).filter(Boolean) as PlayTabFile[]
  }, [guessOrder, files])

  // 视图层最终显示的列表：猜我喜欢 / 随机模式下按生成顺序展示；否则展示筛选后
  const display = guessDisplay ?? shuffledDisplay ?? filtered

  // 只在用户主动切换筛选/随机时回到第 1 页；收藏后台刷新等不重置页码。
  // 随机/猜我喜欢视图单页展示 25 个，仍可在全部打乱结果中翻页；其它视图维持 PLAY_PAGE_SIZE。
  useEffect(() => {
    setPage(1)
  }, [query, filterActor, filterDirector, filterPublisher, filterCode, favoriteOnly, chineseOnly, randomOrder, guessOrder])

  const pageSize = randomOrder || guessOrder ? 25 : PLAY_PAGE_SIZE
  const totalPages = display.length > 0 ? Math.ceil(display.length / pageSize) : 1
  const currentPage = Math.max(1, Math.min(page, totalPages))
  const paged = display.slice((currentPage - 1) * pageSize, currentPage * pageSize)

  function goToPage(next: number) {
    setPage(next)
    scrollPlayPageToTop()
  }

  // 页码实际变化（按钮/快捷键/筛选重置等）后滚回页面顶部
  const prevPageRef = useRef(currentPage)
  useEffect(() => {
    if (prevPageRef.current !== currentPage) {
      prevPageRef.current = currentPage
      scrollPlayPageToTop()
    }
  }, [currentPage])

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
    // 多选：走播放列表接口生成 .m3u（客户端 client 模式下由本机文件服务生成并本地播放）。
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

  // Fisher–Yates 抽 25 个；只有当前 filtered 列表为空时返回
  function shuffleAll<T>(arr: T[]): T[] {
    const a = arr.slice()
    for (let i = a.length - 1; i > 0; i--) {
      const j = Math.floor(Math.random() * (i + 1))
      ;[a[i], a[j]] = [a[j], a[i]]
    }
    return a
  }

  // 随机：打乱全部文件顺序（不截断），单页展示 25 个，可继续翻页查看其余随机结果；
  // 再次点击随机会重新打乱全部并回到第 1 页；翻页不重新打乱。
  // 勾选「只看收藏」时只在喜爱范围内打乱。
  function doRandomShuffle() {
    if (files.length === 0) {
      setMsg('文件库为空')
      return
    }
    let pool = favoriteOnly ? files.filter((f) => favorites.has(normalizeFavoriteCode(f.code))) : files
    if (chineseOnly) pool = pool.filter((f) => isChineseSubtitleName(f.filePath))
    if (pool.length === 0) {
      setMsg(chineseOnly ? '仅中文范围内没有文件' : favoriteOnly ? '收藏范围内没有文件' : '文件库为空')
      return
    }
    const shuffled = shuffleAll(pool)
    setRandomOrder(shuffled.map((f) => f.filePath))
    setGuessOrder(null); setGuessHistory([])
    setQuery('')
    setFilterActor('')
    setFilterDirector('')
    setFilterPublisher('')
    setFilterCode('')
    const scope = [favoriteOnly ? '收藏' : '', chineseOnly ? '中文' : ''].filter(Boolean).join('+')
    setMsg(`已打乱${scope ? scope + '范围内' : ''}全部 ${shuffled.length} 个文件（每页 25 个，可翻页浏览）`)
  }

  // 随机：files 为空时自动先加载再打乱，无需用户先点"加载卡片库"
  async function onRandom25() {
    if (files.length === 0) {
      setMsg('文件库未加载，正在加载全部文件…')
      await onLoad(() => doRandomShuffle())
      return
    }
    doRandomShuffle()
  }

  // 猜我喜欢（实验性）：根据「收藏」番号的演员/导演/发行商/类型/系列前缀偏好，加权随机抽取 25 个（排除已收藏）
  function doGuessLikes() {
    const poolAll = filesRef.current.length > 0 ? filesRef.current : files
    if (poolAll.length === 0) {
      setMsg('文件库为空')
      return
    }
    const favored = poolAll.filter((f) => favorites.has(normalizeFavoriteCode(f.code)))
    const pickPool = chineseOnly ? poolAll.filter((f) => isChineseSubtitleName(f.filePath)) : poolAll
    const candidates = pickPool.filter((f) => !favorites.has(normalizeFavoriteCode(f.code)))
    if (candidates.length === 0) {
      setMsg(chineseOnly ? '仅中文范围内没有可推荐的非收藏文件' : '文件库里没有可推荐的非收藏文件')
      return
    }

    const bump = (m: Map<string, number>, key: string, w = 1) => {
      const k = (key || '').trim()
      if (!k) return
      m.set(k, (m.get(k) ?? 0) + w)
    }
    const actorW = new Map<string, number>()
    const directorW = new Map<string, number>()
    const publisherW = new Map<string, number>()
    const genreW = new Map<string, number>()
    const prefixW = new Map<string, number>()
    for (const f of favored) {
      for (const a of f.actors ?? []) bump(actorW, a, 1)
      bump(directorW, f.director || '', 2)
      bump(publisherW, f.publisher || '', 1.5)
      for (const g of f.genres ?? []) bump(genreW, g, 1)
      if (f.code) bump(prefixW, codePrefix(f.code), 1)
    }
    const norm = (m: Map<string, number>) => {
      let max = 0
      for (const v of m.values()) if (v > max) max = v
      if (max <= 0) return new Map<string, number>()
      const out = new Map<string, number>()
      for (const [k, v] of m) out.set(k, v / max)
      return out
    }
    const na = norm(actorW), nd = norm(directorW), np = norm(publisherW), ng = norm(genreW), nx = norm(prefixW)
    const details = candidates.map((f) => {
      let score = 0
      let reasons = 0
      for (const a of f.actors ?? []) {
        const w = na.get(a)
        if (w) { score += 3.2 * w; reasons++ }
      }
      const wd = nd.get(f.director || '')
      if (wd) { score += 2.0 * wd; reasons++ }
      const wp = np.get(f.publisher || '')
      if (wp) { score += 1.4 * wp; reasons++ }
      for (const g of f.genres ?? []) {
        const w = ng.get(g)
        if (w) { score += 1.4 * w; reasons++ }
      }
      const wx = f.code ? nx.get(codePrefix(f.code)) : 0
      if (wx) { score += 0.8 * wx; reasons++ }
      // 所有候选都有基础权重，保证没有历史偏好时也能挑出 25 个；有偏好者权重更高
      const weight = Math.max(0.05, score + 0.18)
      return { f, weight }
    })

    // Efraimidis–Spirakis 加权无放回抽样：每次点击结果都不同
    const target = Math.min(25, details.length)
    const picked = details
      .map((d) => ({ ...d, key: Math.pow(Math.random(), 1 / d.weight) }))
      .sort((a, b) => b.key - a.key)
      .slice(0, target)
      .map((d) => d.f)

    if (guessOrder && guessOrder.length > 0) {
      setGuessHistory((h) => [...h, guessOrder].slice(-3))
    }
    setGuessOrder(picked.map((f) => f.filePath))
    setRandomOrder(null)
    setFavoriteOnly(false)
    setQuery('')
    setFilterActor('')
    setFilterDirector('')
    setFilterPublisher('')
    setFilterCode('')
    const basis = favored.length > 0 ? `根据 ${favored.length} 个收藏番号的偏好` : '暂无收藏数据，先随机推荐'
    setMsg(`猜我喜欢（实验性）：${basis}，为你挑选 ${picked.length} 个${chineseOnly ? '（仅中文）' : ''}，再次点击可换一批`)
    scrollPlayPageToTop()
  }

  async function onGuessLikes() {
    if (filesRef.current.length === 0) {
      setMsg('文件库未加载，正在加载全部文件…')
      await onLoad(() => doGuessLikes())
      return
    }
    doGuessLikes()
  }

  // 清除：还原所有筛选项（搜索/演员/导演/发行商/番号/随机视图/勾选），并重新加载卡片库刷新页面
  function onClear() {
    setQuery('')
    setFilterActor('')
    setFilterDirector('')
    setFilterPublisher('')
    setFilterCode('')
    setFavoriteOnly(false)
    setChineseOnly(false)
    setRandomOrder(null)
    setGuessOrder(null); setGuessHistory([])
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
    setRandomOrder(null)
    setGuessOrder(null); setGuessHistory([])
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
      PageUp: () => {
        if (guessOrder) {
          if (guessHistory.length === 0) return
          const prev = guessHistory[guessHistory.length - 1]
          setGuessOrder(prev)
          setGuessHistory(guessHistory.slice(0, -1))
          scrollPlayPageToTop()
          setMsg(`猜我喜欢：已返回上一批（还可返回 ${guessHistory.length - 1} 批）`)
          return
        }
        if (currentPage > 1) goToPage(currentPage - 1)
      },
      PageDown: () => {
        // 猜我喜欢模式下 PageDown = 换一批 25 个
        if (guessOrder) {
          void onGuessLikes()
          return
        }
        if (currentPage < totalPages) goToPage(currentPage + 1)
      },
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
            title="只看收藏番号；展示、分页和随机打乱都只在收藏范围内"
          >
            <input
              type="checkbox"
              checked={favoriteOnly}
              onChange={(e) => {
                setFavoriteOnly(e.target.checked)
                setRandomOrder(null)
              }}
              className="accent-[var(--accent)]"
            />
            <Heart size={14} className={favoriteOnly ? 'fill-current text-red-500' : ''} />
            只看收藏
          </label>
          <label
            className="flex items-center gap-1.5 text-sm text-[var(--text-muted)]"
            title="只看带中文字幕的版本（-C / [中文字幕]）；翻页、随机都只在中文范围内，取消勾选恢复全部"
          >
            <input
              type="checkbox"
              checked={chineseOnly}
              onChange={(e) => {
                setChineseOnly(e.target.checked)
                setRandomOrder(null)
                setGuessOrder(null); setGuessHistory([])
              }}
              className="accent-[var(--accent)]"
            />
            <Subtitles size={14} className={chineseOnly ? 'text-[var(--accent)]' : ''} />
            仅中文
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
            title="打乱全部已加载文件的顺序（每页 25 个，可继续翻页；再次点击重新打乱）"
          >
            <Shuffle size={15} /> 随机打乱
          </Button>
          <Button
            variant="outline"
            onClick={() => void onGuessLikes()}
            disabled={loading}
            title="实验性：根据你收藏的番号（演员/导演/发行商/类型/系列）加权随机推荐 25 个，每次点击换一批"
          >
            <Sparkles size={15} /> 猜我喜欢
            <span className="ml-1 rounded bg-[var(--accent)]/15 px-1 py-0.5 text-[10px] text-[var(--accent)]">实验</span>
          </Button>
          {(randomOrder || guessOrder) && (
            <Button
              variant="ghost"
              onClick={() => { setRandomOrder(null); setGuessOrder(null); setGuessHistory([]) }}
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
            {guessOrder ? `猜我喜欢 ${display.length} 个${guessHistory.length > 0 ? `（可返回 ${guessHistory.length} 批）` : ''}：` : randomOrder ? `随机打乱 ${display.length} 个：` : `共 ${display.length} 个`}
            （已选 {selected.size} 个）
          </p>
          <div className="flex items-center gap-2">
            <Button
              variant="outline"
              size="sm"
              disabled={currentPage <= 1}
              onClick={() => goToPage(currentPage - 1)}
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
              onClick={() => goToPage(currentPage + 1)}
            >
              下一页 <ChevronRight size={15} />
            </Button>
          </div>
        </div>
      )}

      <div className={randomOrder || guessOrder ? 'mt-4 grid grid-cols-2 gap-2 sm:grid-cols-3 lg:grid-cols-4 xl:grid-cols-5' : 'mt-4 grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4'}>
        {paged.map((f) => (
          <div
            key={f.filePath}
            className={`group relative cursor-pointer overflow-hidden rounded-xl border bg-[var(--bg-card)] transition-colors ${
              selected.has(f.filePath) ? 'border-[var(--accent)] shadow-[0_0_0_1px_color-mix(in_srgb,var(--accent)_45%,transparent)]' : 'border-[var(--border)] hover:border-[var(--accent)] hover:shadow-[0_0_0_1px_color-mix(in_srgb,var(--accent)_30%,transparent)]'
            }`}
            onClick={() => toggle(f.filePath)}
            onDoubleClick={() => void playSingleLocal(f.filePath)}
            title={f.title}
          >
            <div className="relative">
              <Cover url={f.cover} localFile={f.filePath} promptText="需要补封面" className="aspect-video w-full object-top" />
              <div className="absolute left-2 top-2">
                <FavoriteButton code={f.code} overlay batchCodes={selected.size > 1 && selected.has(f.filePath) ? files.filter((x) => selected.has(x.filePath) && x.code).map((x) => x.code) : undefined} />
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
                  className="mt-1 h-9 px-2 text-[11px] md:h-6 md:px-1 md:text-[10px]"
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
              <div className="flex min-w-0 items-center gap-1.5">
                <p className="truncate text-xs font-semibold text-[var(--accent)]">{f.code || '未识别'}</p>
                {isChineseSubtitleName(f.filePath) && <ChinesePill />}
              </div>
              <p className="line-clamp-2 text-xs text-[var(--text-muted)]">{f.title}</p>
              {f.actors && f.actors.length > 0 && (
                <p className="mt-0.5 truncate text-[10px] text-[var(--text-muted)]">{f.actors.join(' / ')}</p>
              )}
            </div>
            <div className="hover-actions absolute inset-x-0 bottom-0 justify-center gap-1 border-t border-[var(--border)] bg-[var(--bg-hover)] p-1.5 md:border-0 md:bg-black/70">
              <button
                type="button"
                className="rounded bg-[var(--bg-elevated)] min-h-10 md:min-h-0 px-2.5 py-1.5 text-[11px] text-[var(--text)] transition-colors hover:bg-[var(--accent-solid)] hover:text-white active:bg-[var(--accent)] active:brightness-90 md:bg-[var(--bg-hover)] md:px-2 md:py-0.5 md:text-[10px]"
                onClick={(e) => {
                  e.stopPropagation()
                  void playSingleLocal(f.filePath)
                }}
              >
                本地播放
              </button>
              <button
                type="button"
                className="rounded bg-[var(--bg-elevated)] min-h-10 md:min-h-0 px-2.5 py-1.5 text-[11px] text-[var(--text)] transition-colors hover:bg-[var(--accent-solid)] hover:text-white active:bg-[var(--accent)] active:brightness-90 md:bg-[var(--bg-hover)] md:px-2 md:py-0.5 md:text-[10px]"
                onClick={(e) => {
                  e.stopPropagation()
                  onRefreshCover(f.filePath)
                }}
              >
                刷新封面
              </button>
              <button
                type="button"
                className="flex items-center gap-1 rounded bg-[var(--bg-elevated)] min-h-10 md:min-h-0 px-2.5 py-1.5 text-[11px] text-[var(--text)] transition-colors hover:bg-[var(--accent-solid)] hover:text-white active:bg-[var(--accent)] active:brightness-90 md:bg-[var(--bg-hover)] md:px-2 md:py-0.5 md:text-[10px]"
                onClick={(e) => {
                  e.stopPropagation()
                  void generateSubtitle(f.filePath)
                }}
              >
                <Subtitles size={11} /> 生成字幕
              </button>
              {fileControl && (
                <button
                  type="button"
                  className="rounded bg-[var(--bg-elevated)] min-h-10 md:min-h-0 px-2.5 py-1.5 text-[11px] text-[var(--danger)] transition-colors hover:bg-[var(--danger-solid)] hover:text-white active:brightness-90 md:bg-[var(--bg-hover)] md:px-2 md:py-0.5 md:text-[10px]"
                  onClick={(e) => {
                    e.stopPropagation()
                    onDelete(f.filePath)
                  }}
                >
                  <Trash2 size={11} />
                </button>
              )}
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
