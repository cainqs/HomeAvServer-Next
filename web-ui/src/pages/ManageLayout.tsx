import { Fragment, useEffect, useState } from 'react'
import { NavLink, Outlet, useLocation } from 'react-router-dom'
import { ChevronDown, Menu, X } from 'lucide-react'
import { cn } from '../lib/utils'
import { useFileControlEnabled } from '../lib/fileControl'
import { pages, type PageDef } from '../pages'

/** 管理台布局：桌面端左侧固定 Sidebar + 右侧页面内容；手机竖屏（<md）改为顶部导航条 + 抽屉菜单。 */
export function ManageLayout() {
  const fileControl = useFileControlEnabled()
  const visiblePages = pages.filter((p) => fileControl || !p.requiresFileControl)
  const { pathname } = useLocation()
  const [drawerOpen, setDrawerOpen] = useState(false)

  // 路由切换后自动收起抽屉
  useEffect(() => {
    setDrawerOpen(false)
  }, [pathname])

  // Esc 关闭抽屉
  useEffect(() => {
    if (!drawerOpen) return
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') setDrawerOpen(false)
    }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [drawerOpen])

  const currentTitle = visiblePages.find((p) => p.path === pathname)?.title ?? '管理导航'

  function renderNav(onNavigate?: () => void, touch = false) {
    return visiblePages.map((p: PageDef) => (
      <Fragment key={p.path}>
        {p.dividerBefore && <div className="mx-2 my-3 border-t border-[var(--border)]" />}
        <NavLink
          to={p.path}
          onClick={onNavigate}
          className={({ isActive }) =>
            cn(
              'relative mb-0.5 flex items-center gap-2.5 rounded-[8px] px-3 text-[13px] transition-colors duration-150',
              touch ? 'h-11 text-[14px]' : 'h-8',
              'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[var(--ring)]',
              isActive
                ? 'bg-[var(--accent-soft)] font-medium text-[var(--accent)]'
                : 'text-[var(--text-secondary)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
            )
          }
        >
          {({ isActive }) => (
            <>
              <span className={cn('shrink-0', isActive ? 'text-[var(--accent)]' : 'text-[var(--text-muted)]')}>{p.icon}</span>
              <span className="truncate">{p.title}</span>
            </>
          )}
        </NavLink>
      </Fragment>
    ))
  }

  return (
    <>
      {/* 桌面端侧栏（md+） */}
      <aside className="hidden w-[228px] shrink-0 flex-col border-r border-[var(--border)] bg-[color-mix(in_srgb,var(--bg-card)_62%,transparent)] backdrop-blur-2xl md:flex">
        <div className="px-4 pb-2 pt-4 text-[11px] font-semibold uppercase tracking-[0.12em] text-[var(--text-muted)]">
          管理导航
        </div>
        <nav className="flex-1 overflow-y-auto px-2.5 pb-4 pt-1" aria-label="主导航">
          {renderNav()}
        </nav>
        <div className="border-t border-[var(--border)] px-4 py-3 text-[11px] text-[var(--text-muted)]">
          HomeAvServer · 自托管管理台
        </div>
      </aside>

      {/* 手机端导航抽屉（<md） */}
      {drawerOpen && (
        <div className="fixed inset-0 z-50 flex md:hidden" role="dialog" aria-modal="true" aria-label="管理导航">
          <div className="absolute inset-0 bg-black/60" onClick={() => setDrawerOpen(false)} />
          <aside className="safe-top safe-bottom relative z-10 flex h-full w-[272px] max-w-[84vw] flex-col border-r border-[var(--border)] bg-[var(--bg-card)] shadow-2xl">
            <div className="flex shrink-0 items-center justify-between border-b border-[var(--border)] px-4 py-3">
              <div className="text-[11px] font-semibold uppercase tracking-[0.12em] text-[var(--text-muted)]">管理导航</div>
              <button
                type="button"
                aria-label="关闭管理导航"
                onClick={() => setDrawerOpen(false)}
                className="inline-flex h-10 w-10 items-center justify-center rounded-lg text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]"
              >
                <X size={18} />
              </button>
            </div>
            <nav className="min-h-0 flex-1 overflow-y-auto overscroll-contain px-2.5 py-2" aria-label="主导航">
              {renderNav(() => setDrawerOpen(false), true)}
            </nav>
            <div className="border-t border-[var(--border)] px-4 py-3 text-[11px] text-[var(--text-muted)]">
              HomeAvServer · 自托管管理台
            </div>
          </aside>
        </div>
      )}

      {/* 右侧内容列 */}
      <div className="flex min-h-0 min-w-0 flex-1 flex-col">
        {/* 手机端：当前页面标题 + 打开导航抽屉 */}
        <div className="flex shrink-0 items-center border-b border-[var(--border)] bg-[color-mix(in_srgb,var(--bg-card)_62%,transparent)] px-3 py-2 md:hidden">
          <button
            type="button"
            onClick={() => setDrawerOpen(true)}
            aria-label="打开管理导航"
            aria-expanded={drawerOpen}
            className="flex h-10 min-w-0 flex-1 items-center gap-2 rounded-[9px] border border-[var(--border)] bg-[var(--bg-input)] px-3 text-left text-[13px] text-[var(--text)]"
          >
            <Menu size={17} className="shrink-0 text-[var(--text-muted)]" />
            <span className="truncate font-medium">{currentTitle}</span>
            <ChevronDown size={15} className="ml-auto shrink-0 text-[var(--text-muted)]" />
          </button>
        </div>
        <main className="min-w-0 flex-1 overflow-y-auto overscroll-y-contain pb-[env(safe-area-inset-bottom)] md:pb-0">
          <Outlet />
        </main>
      </div>
    </>
  )
}
