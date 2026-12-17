import { useCallback, useEffect, useState } from 'react'

const STORAGE_KEY = 'homeav_cover_mosaic_v1'
const EVENT_NAME = 'homeav:cover-mosaic-changed'

export function isCoverMosaicEnabled(): boolean {
  try { return localStorage.getItem(STORAGE_KEY) === '1' } catch { return false }
}

export function applyCoverMosaic(enabled: boolean) {
  try {
    document.documentElement.classList.toggle('cover-mosaic', enabled)
    if (document.body) document.body.classList.toggle('cover-mosaic', enabled)
  } catch { /* ignore */ }
}

export function setCoverMosaicEnabled(enabled: boolean) {
  try { localStorage.setItem(STORAGE_KEY, enabled ? '1' : '0') } catch { /* ignore */ }
  applyCoverMosaic(enabled)
  try { window.dispatchEvent(new CustomEvent(EVENT_NAME, { detail: enabled })) } catch { /* ignore */ }
}

export function useCoverMosaic(): [boolean, (enabled: boolean) => void] {
  const [enabled, setEnabled] = useState<boolean>(() => isCoverMosaicEnabled())
  useEffect(() => {
    applyCoverMosaic(enabled)
    const sync = () => {
      const next = isCoverMosaicEnabled()
      applyCoverMosaic(next)
      setEnabled(next)
    }
    const onStorage = (e: StorageEvent) => { if (e.key === STORAGE_KEY) sync() }
    const onCustom = () => sync()
    window.addEventListener('storage', onStorage)
    window.addEventListener(EVENT_NAME, onCustom)
    return () => {
      window.removeEventListener('storage', onStorage)
      window.removeEventListener(EVENT_NAME, onCustom)
    }
  }, [enabled])
  const update = useCallback((next: boolean) => {
    setCoverMosaicEnabled(next)
    setEnabled(next)
  }, [])
  return [enabled, update]
}
