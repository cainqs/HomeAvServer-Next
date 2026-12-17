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
      <aside className="flex w-60 shrink-0 flex-col border-r border-[var(--border)] bg-[color-mix(in_srgb,var(--bg-card)_70%,transparent)]">
        <div className="flex items-center gap-2 px-5 py-4 text-lg font-bold tracking-wide">
          <span className="inline-block h-2.5 w-2.5 rounded-full bg-[var(--accent)] shadow-[0_0_12px_var(--accent)]" />
          <span className="text-[var(--accent)]">Home</span>
          <span>Server</span>
        </div>
        <div className="mx-5 mb-3 border-t border-[var(--border)]" />
        <nav className="flex-1 overflow-y-auto px-3 pb-4">
          {visiblePages.map((p) => (
            <Fragment key={p.path}>
              {p.dividerBefore && <div className="mx-2 my-3 border-t border-[var(--border)]" />}
              <NavLink
                to={p.path}
                className={({ isActive }) =>
                  cn(
                    'mb-0.5 flex items-center gap-2.5 rounded-lg px-3 py-2 text-sm transition-all duration-150',
                    isActive
                      ? 'bg-[var(--accent-soft)] font-medium text-[var(--accent)]'
                      : 'text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
                  )
                }
              >
                <span className="shrink-0">{p.icon}</span>
                <span>{p.title}</span>
              </NavLink>
            </Fragment>
          ))}
        </nav>
        <div className="px-5 pb-4 text-[11px] text-[var(--text-muted)]/70">HomeAvServer · 自托管管理台</div>
      </aside>
      <main className="flex-1 overflow-y-auto">
        <Outlet />
      </main>
    </>
  )
}
