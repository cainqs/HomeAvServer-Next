import { useEffect, useState } from 'react'
import { get, post } from '../api/client'

// 与后端 JavLibraryCrawler.Services.FavoriteCode.Normalize 同规则（三端需一致）：
// 统一小写带连字符（VDD100 / vdd_100 → vdd-100）；带后缀原样小写各自独立（vdd-100a、vdd-100-c）。
export function normalizeFavoriteCode(raw: string | null | undefined): string {
  if (!raw) return ''
  let s = raw.trim().toLowerCase()
  s = s.replace(/_/g, '-').replace(/[－—–]/g, '-')
  s = s.replace(/\s+/g, '-')
  s = s.replace(/-{2,}/g, '-').replace(/^-+|-+$/g, '')
  if (!s) return ''
  if (!s.includes('-')) {
    const m = s.match(/^(.+?[a-z])(\d.*)$/)
    if (m) s = `${m[1]}-${m[2]}`
  }
  return s
}

type Listener = () => void

let codes = new Set<string>()
let loaded = false
let loading = false
let lastFetch = 0
const listeners = new Set<Listener>()

function emit() {
  listeners.forEach((l) => l())
}

function toSet(list: string[] | undefined | null): Set<string> {
  return new Set((list ?? []).map(normalizeFavoriteCode).filter(Boolean))
}

async function fetchCodes() {
  if (loading) return
  loading = true
  try {
    const res = await get<{ codes?: string[] }>('/api/favorites')
    codes = toSet(res?.codes)
    loaded = true
    lastFetch = Date.now()
    emit()
  } catch {
    /* 网络失败保持旧值 */
  } finally {
    loading = false
  }
}

function ensureLoaded() {
  if (loading) return
  // 首次加载；或距上次拉取超过 3 秒时后台刷新（多端同步）
  if (!loaded || Date.now() - lastFetch > 3000) {
    lastFetch = Date.now()
    void fetchCodes()
  }
}

export function isFavoriteCode(code: string | null | undefined): boolean {
  const n = normalizeFavoriteCode(code)
  return n !== '' && codes.has(n)
}

export async function toggleFavoriteCode(code: string): Promise<boolean> {
  const n = normalizeFavoriteCode(code)
  if (!n) return false
  const res = await post<{ favorited?: boolean; codes?: string[] }>('/api/favorites/toggle', { code: n })
  if (res?.codes) codes = toSet(res.codes)
  else if (typeof res?.favorited === 'boolean') {
    const next = new Set(codes)
    if (res.favorited) next.add(n)
    else next.delete(n)
    codes = next
  }
  loaded = true
  lastFetch = Date.now()
  emit()
  return !!res?.favorited
}

export async function addFavoriteCodes(input: string[]): Promise<string[]> {
  const res = await post<{ added?: string[]; codes?: string[] }>('/api/favorites/add', { codes: input })
  if (res?.codes) codes = toSet(res.codes)
  loaded = true
  lastFetch = Date.now()
  emit()
  return res?.added ?? []
}

export async function removeFavoriteCodes(input: string[]): Promise<string[]> {
  const res = await post<{ codes?: string[] }>('/api/favorites/remove', { codes: input })
  if (res?.codes) codes = toSet(res.codes)
  loaded = true
  lastFetch = Date.now()
  emit()
  return res?.codes ?? []
}

/** 订阅全局喜爱集合；任意组件 toggle 后所有使用该 hook 的组件同步刷新。 */
export function useFavorites() {
  const [, setTick] = useState(0)
  useEffect(() => {
    const l = () => setTick((t) => t + 1)
    listeners.add(l)
    ensureLoaded()
    return () => {
      listeners.delete(l)
    }
  }, [])
  return {
    favorites: codes,
    isFavorite: isFavoriteCode,
    toggle: toggleFavoriteCode,
    addCodes: addFavoriteCodes,
    removeCodes: removeFavoriteCodes,
  }
}
