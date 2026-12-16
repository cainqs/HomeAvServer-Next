import { createContext, useCallback, useContext } from 'react'
import type { ReactNode } from 'react'
import { playLocal } from './playLocal'

interface PlayerContextValue {
  /**
   * 在当前访问网页的电脑上打开本地播放器（PotPlayer / IINA / VLC）并播放指定文件。
   * 通过 deep-link（potplayer:// / iina:// / vlc://）触发，浏览器自动唤起已注册的客户端。
   */
  playLocal: (path: string) => boolean
}

const PlayerContext = createContext<PlayerContextValue | null>(null)

export function usePlayer(): PlayerContextValue {
  const ctx = useContext(PlayerContext)
  if (!ctx) throw new Error('usePlayer must be used within PlayerProvider')
  return ctx
}

export function PlayerProvider({ children }: { children: ReactNode }) {
  const value = useCallback<PlayerContextValue['playLocal']>(
    (path) => playLocal(path),
    [],
  )

  return <PlayerContext.Provider value={{ playLocal: value }}>{children}</PlayerContext.Provider>
}
