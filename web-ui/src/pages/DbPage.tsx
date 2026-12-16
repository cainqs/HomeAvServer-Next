import React, { useMemo, useState } from 'react'
import { Database, RefreshCw } from 'lucide-react'
import { post } from '../api/client'
import { Cover } from '../components/Cover'
import { FavoriteButton } from '../components/FavoriteButton'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Input } from '../components/ui/input'
import { Spinner } from '../components/ui/spinner'
import { cn } from '../lib/utils'

interface Video {
  id: number
  code: string
  title: string
  actors: string[] | null
  director: string
  publisher: string
  cover: string
  url: string
  uuid: string
  infos: string
  avLength: string
  localPic: string
  site: number
  releaseDate: string
  fileNameWithoutExtension: string
}

// 来源名：与后端 videos.site（javlibrary=0 / javbus=1）对应
const SITE_NAMES: Record<number, string> = { 0: 'javlibrary', 1: 'javbus' }

// 一个番号 = 一个 item；同番号多个来源行作为「variant」，用封面下小圆点切换
interface VideoGroup {
  code: string
  variants: Video[]
}

export function DbPage() {
  const [keyword, setKeyword] = useState('')
  const [videos, setVideos] = useState<Video[]>([])
  const [total, setTotal] = useState(0)
  const [searching, setSearching] = useState(false)
  const [error, setError] = useState('')
  const [msg, setMsg] = useState('')
  const [refreshing, setRefreshing] = useState<string | null>(null)
  // 每个番号当前高亮的来源 variant 在组内的下标；缺失 = 默认第一个（javlibrary 优先）
  const [activeVariant, setActiveVariant] = useState<Record<string, number>>({})

  // 后端已按 site 偏好排序（javlibrary 在前），同番号的多来源行分到一组
  const groups = useMemo<VideoGroup[]>(() => {
    const map = new Map<string, Video[]>()
    for (const v of videos) {
      const key = v.code || `id-${v.id}`
      const arr = map.get(key) ?? []
      arr.push(v)
      map.set(key, arr)
    }
    return [...map.entries()].map(([code, variants]) => ({ code, variants }))
  }, [videos])

  function getActive(g: VideoGroup): Video {
    const idx = activeVariant[g.code] ?? 0
    return g.variants[idx] ?? g.variants[0]
  }

  async function onSearch() {
    if (!keyword.trim()) return
    setSearching(true)
    setError('')
    setMsg('')
    try {
      const res = await post<{ total: number; videos: Video[] }>('/api/db/search', { keyword: keyword.trim() })
      setVideos(res.videos ?? [])
      setTotal(res.total ?? 0)
      setActiveVariant({})
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSearching(false)
    }
  }

  async function onRefresh(v: Video) {
    setRefreshing(v.code)
    setMsg('')
    try {
      const res = await post<{ cover: string }>('/api/db/refresh-cover', {
        code: v.code,
        title: v.title,
        url: v.url,
        coverImage: v.cover,
        uuid: v.uuid,
        infos: v.infos,
        site: v.site,
        releaseDate: v.releaseDate,
        fileNameWithoutExtension: v.fileNameWithoutExtension,
      })
      setMsg(`已刷新 ${v.code} 的封面`)
      // 只更新当前 variant 的封面（按 code+site 精确定位；bust cache with timestamp）
      setVideos((prev) =>
        prev.map((x) =>
          x.code === v.code && x.site === v.site ? { ...x, cover: res.cover ? `${res.cover}#t=${Date.now()}` : x.cover } : x,
        ),
      )
    } catch (e) {
      setMsg(`刷新失败：${(e as Error).message}`)
    } finally {
      setRefreshing(null)
    }
  }

  const sourceName = (site: number) => SITE_NAMES[site] ?? (site != null ? `站点 ${site}` : '')

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">数据库</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">按番号/前缀搜索视频数据库</p>

      <Card className="mt-6">
        <CardContent className="flex gap-2 pt-5">
          <Input
            value={keyword}
            onChange={(e) => setKeyword(e.target.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && !e.nativeEvent.isComposing && e.keyCode !== 229) onSearch() }}
            placeholder="如 ABC-123 或 ABC"
          />
          <Button onClick={onSearch} disabled={searching || !keyword.trim()}>
            <Database size={15} />
            {searching ? '搜索中...' : '搜索'}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {msg && <p className="mt-3 text-sm text-[var(--text)]">{msg}</p>}
      {searching && (
        <div className="mt-4 flex justify-center">
          <Spinner className="h-6 w-6" />
        </div>
      )}

      {groups.length > 0 && <p className="mt-4 text-sm text-[var(--text-muted)]">共 {groups.length} 个番号（{total} 条来源记录）</p>}

      <div className="mt-4 grid grid-cols-1 gap-4 md:grid-cols-2 xl:grid-cols-3">
        {groups.map((g) => {
          const v = getActive(g)
          const siteName = sourceName(v.site)
          return (
            <Card key={g.code} className="overflow-hidden">
              <div className="relative aspect-video w-full overflow-hidden bg-[var(--bg-hover)]">
                <Cover url={v.cover} className="h-full w-full" />
                <div className="absolute right-2 top-2">
                  <FavoriteButton code={g.code} overlay />
                </div>
              </div>
              {/* 同一封面的来源切换：小圆点，选中的高亮 */}
              {g.variants.length > 1 && (
                <div className="flex items-center justify-center gap-2 bg-[var(--bg-hover)]/50 py-1.5">
                  {g.variants.map((variant, i) => {
                    const active = getActive(g) === variant
                    return (
                      <button
                        key={`${g.code}-${variant.site ?? i}`}
                        onClick={() => setActiveVariant((prev) => ({ ...prev, [g.code]: i }))}
                        title={sourceName(variant.site) || `来源 ${i + 1}`}
                        className={cn(
                          'h-2.5 w-2.5 rounded-full transition-all',
                          active
                            ? 'scale-125 bg-[var(--accent)] ring-2 ring-[var(--accent)]/40'
                            : 'bg-[var(--border)] hover:bg-[var(--text-muted)]',
                        )}
                      />
                    )
                  })}
                </div>
              )}
              <div className="space-y-1 p-4">
                <div className="flex flex-wrap items-baseline gap-2">
                  <span className="text-base font-semibold text-[var(--accent)]">{v.code}</span>
                  {siteName && (
                    <span className="rounded-full bg-[var(--bg-hover)] px-1.5 py-0.5 text-[10px] font-medium text-[var(--accent)]">
                      {siteName}
                    </span>
                  )}
                  {v.releaseDate && <span className="text-xs text-[var(--text-muted)]">{v.releaseDate}</span>}
                  {v.avLength && <span className="text-xs text-[var(--text-muted)]">{v.avLength}</span>}
                </div>
                <p className="line-clamp-2 text-sm" title={v.title}>{v.title}</p>
                {v.actors && v.actors.length > 0 && (
                  <p className="text-xs text-[var(--text-muted)]" title={v.actors.join(' / ')}>
                    <span className="text-[var(--text-muted)]/70">演员：</span>
                    {v.actors.join(' / ')}
                  </p>
                )}
                {v.director && (
                  <p className="text-xs text-[var(--text-muted)]">
                    <span className="text-[var(--text-muted)]/70">导演：</span>{v.director}
                  </p>
                )}
                {v.publisher && (
                  <p className="text-xs text-[var(--text-muted)]">
                    <span className="text-[var(--text-muted)]/70">发行：</span>{v.publisher}
                  </p>
                )}
                {v.infos && <p className="line-clamp-3 text-xs text-[var(--text-muted)]" title={v.infos}>{v.infos}</p>}
                <Button
                  size="sm"
                  variant="outline"
                  className="mt-2"
                  onClick={() => onRefresh(v)}
                  disabled={refreshing === v.code}
                >
                  <RefreshCw size={13} className={refreshing === v.code ? 'animate-spin' : ''} />
                  {refreshing === v.code ? '刷新中...' : '刷新封面'}
                </Button>
              </div>
            </Card>
          )
        })}
        {/* 无结果占位（有图标时） */}
        {videos.length === 0 && !searching && keyword && (
          <div className="col-span-full py-16 text-center text-sm text-[var(--text-muted)]">未找到「{keyword}」的番号</div>
        )}
      </div>
    </div>
  )
}