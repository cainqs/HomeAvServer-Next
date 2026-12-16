import { Navigate, Route, Routes } from 'react-router-dom'
import { TopNav } from './components/TopNav'
import { ManageLayout } from './pages/ManageLayout'
import { pages } from './pages'
import { AvPlayerPage } from './pages/avplayer/AvPlayerPage'
import { CrawlerLayout } from './pages/crawler/CrawlerLayout'
import { CrawlerHome } from './pages/crawler/CrawlerHome'
import { TasksPage } from './pages/crawler/TasksPage'
import { TaskDetailsPage } from './pages/crawler/TaskDetailsPage'

export default function App() {
  return (
    <div className="flex h-screen flex-col overflow-hidden bg-[var(--bg)] text-[var(--text)]">
      <TopNav />
      <div className="flex min-h-0 flex-1">
        <Routes>
          <Route path="/" element={<Navigate to={pages[0].path} replace />} />
          <Route element={<ManageLayout />}>
            {pages.map((p) => (
              <Route key={p.path} path={p.path} element={p.element} />
            ))}
          </Route>
          <Route path="/avplayer" element={<AvPlayerPage />} />
          <Route path="/crawler" element={<CrawlerLayout />}>
            <Route index element={<CrawlerHome />} />
            <Route path="tasks" element={<TasksPage />} />
            <Route path="tasks/:taskId" element={<TaskDetailsPage />} />
          </Route>
        </Routes>
      </div>
    </div>
  )
}
// MARKER-2026-09-04-19-40
// MARKER-2026-09-04-19-45
