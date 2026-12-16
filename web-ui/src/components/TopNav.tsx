import { Link, useLocation } from 'react-router-dom'
import { Bug, Clapperboard, LayoutGrid } from 'lucide-react'
import { cn } from '../lib/utils'

const links = [
  { to: '/drives', label: '管理', icon: <LayoutGrid size={16} />, section: 'manage' },
  { to: '/avplayer', label: 'AvPlayer', icon: <Clapperboard size={16} />, section: 'avplayer' },
  { to: '/crawler', label: '爬虫', icon: <Bug size={16} />, section: 'crawler' },
] as const

/** 全局顶部导航：管理 / AvPlayer / 爬虫 三系统入口。 */
export function TopNav() {
  const { pathname } = useLocation()

  function isActive(section: string): boolean {
    if (section === 'avplayer') return pathname.startsWith('/avplayer')
    if (section === 'crawler') return pathname.startsWith('/crawler')
    return !pathname.startsWith('/avplayer') && !pathname.startsWith('/crawler')
  }

  return (
    <header className="relative z-10 flex h-12 shrink-0 items-center gap-1 border-b border-[var(--border)] bg-[color-mix(in_srgb,var(--bg-card)_86%,transparent)] px-4 backdrop-blur">
      <div className="mr-6 flex items-center gap-2 text-sm font-bold tracking-wide">
        <span className="inline-block h-2.5 w-2.5 rounded-full bg-[var(--accent)] shadow-[0_0_12px_var(--accent)]" />
        <span>
          <span className="text-[var(--accent)]">Home</span>Server
        </span>
      </div>
      <nav className="flex items-center gap-1">
        {links.map((l) => {
          const active = isActive(l.section)
          return (
            <Link
              key={l.to}
              to={l.to}
              className={cn(
                'relative flex h-8 items-center gap-1.5 rounded-lg px-3 text-sm transition-all duration-150',
                active
                  ? 'bg-[var(--accent-soft)] font-medium text-[var(--accent)]'
                  : 'text-[var(--text-muted)] hover:bg-[var(--bg-hover)] hover:text-[var(--text)]',
              )}
            >
              {l.icon}
              <span>{l.label}</span>
              {active && <span className="absolute inset-x-2 -bottom-[9px] h-0.5 rounded-full bg-[var(--accent)]" />}
            </Link>
          )
        })}
      </nav>
    </header>
  )
}