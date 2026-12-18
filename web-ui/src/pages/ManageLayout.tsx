import { Fragment } from 'react'
import { NavLink, Outlet } from 'react-router-dom'
import { cn } from '../lib/utils'
import { useFileControlEnabled } from '../lib/fileControl'
import { pages } from '../pages'

/** 管理台布局：左侧 Sidebar + 右侧页面内容。 */
export function ManageLayout() {
  const fileControl = useFileControlEnabled()
  const visiblePages = pages.filter((p) => fileControl || !p.requiresFileControl)
  return (
    <>
      <aside className="flex w-[228px] shrink-0 flex-col border-r border-[var(--border)] bg-[color-mix(in_srgb,var(--bg-card)_62%,transparent)] backdrop-blur-2xl">
        <div className="px-4 pb-2 pt-4 text-[11px] font-semibold uppercase tracking-[0.12em] text-[var(--text-muted)]">
          管理导航
        </div>
        <nav className="flex-1 overflow-y-auto px-2.5 pb-4 pt-1" aria-label="主导航">
          {visiblePages.map((p) => (
            <Fragment key={p.path}>
              {p.dividerBefore && <div className="mx-2 my-3 border-t border-[var(--border)]" />}
              <NavLink
                to={p.path}
                className={({ isActive }) =>
                  cn(
                    'relative mb-0.5 flex h-8 items-center gap-2.5 rounded-[8px] px-3 text-[13px] transition-colors duration-150',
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
          ))}
        </nav>
        <div className="border-t border-[var(--border)] px-4 py-3 text-[11px] text-[var(--text-muted)]">
          HomeAvServer · 自托管管理台
        </div>
      </aside>
      <main className="flex-1 overflow-y-auto">
        <Outlet />
      </main>
    </>
  )
}
