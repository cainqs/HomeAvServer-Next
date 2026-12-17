import { Navigate, Route, Routes } from 'react-router-dom'
import { TopNav } from './components/TopNav'
import { ManageLayout } from './pages/ManageLayout'
import { pages } from './pages'
import { useFileControlEnabled } from './lib/fileControl'
import { AvPlayerPage } from './pages/avplayer/AvPlayerPage'
import { CrawlerLayout } from './pages/crawler/CrawlerLayout'
import { CrawlerHome } from './pages/crawler/CrawlerHome'
import { TasksPage } from './pages/crawler/TasksPage'
import { TaskDetailsPage } from './pages/crawler/TaskDetailsPage'
import { TaskDetailWindowPage } from './pages/crawler/TaskDetailWindowPage'
import { CodePlayPage } from './pages/CodePlayPage'

function FileControlDisabledPage() {
  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">文件控制功能未启用</h1>
      <p className="mt-2 text-sm text-[var(--text-muted)]">
        清理文件夹、重命名、选择保留、去重等修改文件的功能当前未开启。请在配置中心开启「文件控制功能」后使用；补封面、番号播放等文件读取类功能不受影响。
      </p>
    </div>
  )
}

export default function App() {
  const fileControl = useFileControlEnabled()
  return (
    <div className="flex h-screen flex-col overflow-hidden bg-[var(--bg)] text-[var(--text)]">
      <TopNav />
      <div className="flex min-h-0 flex-1">
        <Routes>
          <Route path="/" element={<Navigate to={pages[0].path} replace />} />
          <Route element={<ManageLayout />}>
            {pages.map((p) => (
              <Route
                key={p.path}
                path={p.path}
                element={p.requiresFileControl && !fileControl ? <FileControlDisabledPage /> : p.element}
              />
            ))}
            {/* 番号播放保留路由（侧栏不显示） */}
            <Route path="/code-play" element={<CodePlayPage />} />
            {/* 旧全局去重链接重定向到合并后的去重页 */}
            <Route path="/global-duplicate" element={<Navigate to="/duplicate" replace />} />
          </Route>
          <Route path="/avplayer" element={<AvPlayerPage />} />
          <Route path="/crawler/tasks-window" element={<TaskDetailWindowPage />} />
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
