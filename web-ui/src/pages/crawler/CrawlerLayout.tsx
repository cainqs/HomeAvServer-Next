import { NavLink, Outlet } from 'react-router-dom'
import { Bug, Home, ListOrdered } from 'lucide-react'
import { cn } from '../../lib/utils'

const navItems = [
  { to: '/crawler', label: '首页', icon: <Home size={15} />, end: true },
  { to: '/crawler/tasks', label: '任务', icon: <ListOrdered size={15} />, end: false },
]

/** 爬虫段布局：子导航 + 子路由出口。 */
export function CrawlerLayout() {
  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden">
      <nav className="flex flex-wrap items-center gap-1 border-b border-[var(--border)] bg-[var(--bg-card)] px-3 py-2 sm:px-4">
        <span className="mr-3 flex items-center gap-1.5 text-sm font-semibold">
          <Bug size={16} className="text-[var(--accent)]" /> 爬虫
        </span>
        {navItems.map((item) => (
          <NavLink
            key={item.to}
            to={item.to}
            end={item.end}
            className={({ isActive }) =>
              cn(
                'flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-sm transition-colors',
                isActive
                  ? 'bg-[var(--bg-hover)] text-[var(--text)]'
                  : 'text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
              )
            }
          >
            {item.icon}
            <span>{item.label}</span>
          </NavLink>
        ))}
      </nav>
      <div className="min-h-0 min-w-0 flex-1 overflow-y-auto overscroll-y-contain pb-[env(safe-area-inset-bottom)]">
        <Outlet />
      </div>
    </div>
  )
}
