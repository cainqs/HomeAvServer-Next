import { useState } from 'react'
import { ImageOff } from 'lucide-react'
import { coverUrl } from '../lib/cover'
import { cn } from '../lib/utils'

export function Cover({ url, className }: { url?: string | null; className?: string }) {
  const [failed, setFailed] = useState(false)
  const src = coverUrl(url)

  if (!src || failed) {
    return (
      <div
        className={cn(
          'flex h-full w-full max-w-full items-center justify-center bg-[var(--bg-hover)] text-[var(--text-muted)]',
          className,
        )}
      >
        <ImageOff size={20} />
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
      onError={() => setFailed(true)}
    />
  )
}
