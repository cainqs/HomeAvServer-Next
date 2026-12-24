import { useEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { ArrowUp, ChevronRight, Folder, HardDrive } from 'lucide-react'
import { get } from '../api/client'
import { cn } from '../lib/utils'
import { Button } from './ui/button'
import { Input } from './ui/input'
import { Spinner } from './ui/spinner'

interface BrowseItem {
  name: string
  path: string
  hasChildren: boolean
}
interface BrowseResult {
  current: string | null
  parent: string | null
  items: BrowseItem[]
}

export function FolderPicker({
  value,
  onChange,
  placeholder,
  className,
}: {
  value: string
  onChange: (v: string) => void
  placeholder?: string
  className?: string
}) {
  const [open, setOpen] = useState(false)
  const [browsePath, setBrowsePath] = useState<string | undefined>(undefined)
  const [openUp, setOpenUp] = useState(false)
  const [panelMaxHeight, setPanelMaxHeight] = useState(480)
  const panelRef = useRef<HTMLDivElement>(null)

  const { data, isLoading } = useQuery({
    queryKey: ['browse', browsePath ?? ''],
    queryFn: () => get<BrowseResult>(`/api/browse?path=${encodeURIComponent(browsePath ?? '')}`),
    enabled: open,
  })

  // 点击空白处或按 Esc 关闭
  useEffect(() => {
    if (!open) return
    function onDown(e: MouseEvent) {
      if (panelRef.current && !panelRef.current.contains(e.target as Node)) {
        setOpen(false)
      }
    }
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') setOpen(false)
    }
    document.addEventListener('mousedown', onDown)
    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('mousedown', onDown)
      document.removeEventListener('keydown', onKey)
    }
  }, [open])

  // 依据触发点与视口边缘的空间决定向下/向上展开。面板本身用 max-height 限制在视口内，
  // 内部列表 flex-1 自适应占用剩余空间：内容少时面板收缩到内容高度（尽量一次展示齐全），
  // 内容多时只在列表区域内滚动（overscroll-contain 防止滚动穿透到页面）。
  function measure() {
    const el = panelRef.current
    if (!el) return
    const r = el.getBoundingClientRect()
    const spaceBelow = window.innerHeight - r.bottom
    const spaceAbove = r.top
    if (spaceBelow < 300 && spaceAbove > spaceBelow) {
      setOpenUp(true)
      setPanelMaxHeight(Math.max(160, spaceAbove - 12))
    } else {
      setOpenUp(false)
      setPanelMaxHeight(Math.max(160, spaceBelow - 12))
    }
  }

  // 打开期间窗口尺寸变化时重新测量，避免面板超出视口
  useEffect(() => {
    if (!open) return
    function onResize() {
      measure()
    }
    window.addEventListener('resize', onResize)
    return () => window.removeEventListener('resize', onResize)
  })

  function openPanel() {
    measure()
    setBrowsePath(value || undefined)
    setOpen(true)
  }

  return (
    <div className={cn('relative min-w-0 flex-1 basis-full sm:basis-0', className)} ref={panelRef}>
      <div className="flex gap-2">
        <Input
          value={value}
          onChange={(e) => onChange(e.target.value)}
          onClick={() => {
            if (!open) openPanel()
          }}
          placeholder={placeholder ?? '点击选择或输入文件夹路径'}
          title={value ? `${value}（点击选择目录）` : '点击选择目录'}
          className="cursor-pointer"
        />
      </div>

      {open && (
        <div
          className={cn(
            'absolute left-0 z-30 flex w-full min-w-0 flex-col rounded-xl border border-[var(--border)] bg-[var(--bg-card)] shadow-2xl',
            openUp ? 'bottom-full mb-1' : 'mt-1',
          )}
          style={{ maxHeight: panelMaxHeight }}
        >
          <div className="flex shrink-0 flex-wrap items-center gap-1.5 border-b border-[var(--border)] px-2 py-2">
            <Button type="button" size="sm" variant="ghost" onClick={() => setBrowsePath(undefined)}>
              根目录
            </Button>
            {browsePath && (
              <Button
                type="button"
                size="sm"
                variant="ghost"
                onClick={() => setBrowsePath(data?.parent ?? undefined)}
                disabled={!data?.parent}
              >
                <ArrowUp size={13} /> 上一级
              </Button>
            )}
            <Button
              type="button"
              size="sm"
              variant="secondary"
              className="ml-auto"
              disabled={!browsePath}
              onClick={() => {
                if (browsePath) {
                  onChange(browsePath)
                  setOpen(false)
                }
              }}
            >
              选择此目录
            </Button>
          </div>

          {data?.current && (
            <div className="shrink-0 break-all border-b border-[var(--border)] bg-[var(--bg)] px-3 py-2 text-xs text-[var(--text-muted)]">
              {data.current}
            </div>
          )}

          <div className="min-h-0 flex-1 overflow-y-auto overscroll-contain py-1">
            {isLoading && (
              <div className="flex justify-center py-6">
                <Spinner className="h-5 w-5" />
              </div>
            )}
            {data?.items.map((it) => (
              <button
                key={it.path}
                type="button"
                className="flex w-full items-center gap-2 px-3 py-2.5 text-left text-sm hover:bg-[var(--bg-hover)] md:py-1.5"
                onClick={() => setBrowsePath(it.path)}
              >
                {browsePath === undefined ? (
                  <HardDrive size={14} className="shrink-0 text-[var(--accent)]" />
                ) : (
                  <Folder size={14} className="shrink-0 text-[var(--warn)]" />
                )}
                <span className="truncate" title={it.path}>{it.name}</span>
                {it.hasChildren && <ChevronRight size={13} className="ml-auto shrink-0 text-[var(--text-muted)]" />}
              </button>
            ))}
            {data && data.items.length === 0 && !isLoading && (
              <div className="px-3 py-4 text-center text-xs text-[var(--text-muted)]">无子目录</div>
            )}
          </div>
        </div>
      )}
    </div>
  )
}
