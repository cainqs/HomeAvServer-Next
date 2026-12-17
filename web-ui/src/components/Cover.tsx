import { useEffect, useRef, useState } from 'react'
import { ImageOff } from 'lucide-react'
import { coverUrl, fetchLocalCover, invalidateLocalCover } from '../lib/cover'
import { cn } from '../lib/utils'

/**
 * 封面组件：优先读取视频同目录同名 .jpg/.jpeg/.png（本地秒开），
 * 本地不存在或打不开时回退远程封面 URL；都不可用时显示提示（文件页面传「需要补封面」）。
 */
export function Cover({
  url,
  localFile,
  className,
  promptText,
}: {
  url?: string | null
  localFile?: string | null
  className?: string
  promptText?: string
}) {
  const [src, setSrc] = useState('')
  const [failed, setFailed] = useState(false)
  const usingLocalRef = useRef(false)

  useEffect(() => {
    let cancelled = false
    setSrc('')
    setFailed(false)
    usingLocalRef.current = false
    ;(async () => {
      if (localFile) {
        const local = await fetchLocalCover(localFile)
        if (cancelled) return
        if (local) {
          usingLocalRef.current = true
          setSrc(local)
          return
        }
      }
      const remote = coverUrl(url)
      if (cancelled) return
      if (remote) {
        usingLocalRef.current = false
        setSrc(remote)
        return
      }
      setFailed(true)
    })()
    return () => { cancelled = true }
  }, [localFile, url])

  function onError() {
    if (usingLocalRef.current && localFile) {
      invalidateLocalCover(localFile)
      usingLocalRef.current = false
      const remote = coverUrl(url)
      if (remote) {
        setSrc(remote)
        return
      }
    }
    setFailed(true)
  }

  if (!src || failed) {
    return (
      <div
        className={cn(
          'flex h-full w-full max-w-full items-center justify-center bg-[var(--bg-hover)] text-[var(--text-muted)]',
          failed && promptText ? 'px-2 text-center text-xs leading-tight' : '',
          className,
        )}
      >
        {failed && promptText ? <span>{promptText}</span> : <ImageOff size={20} />}
      </div>
    )
  }

  return (
    <img
      src={src}
      data-cover="1"
      alt=""
      loading="lazy"
      className={cn('h-full w-full max-w-full object-cover', className)}
      onError={onError}
    />
  )
}
