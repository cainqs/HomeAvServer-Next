import { useEffect, useState } from 'react'
import { Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { TopNav } from './components/TopNav'
import { GlobalToast } from './components/GlobalToast'
import { OnlinePlayerOverlay } from './components/OnlinePlayerOverlay'
import { ManageLayout } from './pages/ManageLayout'
import { pages } from './pages'
import { useFileControlEnabled } from './lib/fileControl'
import { cn } from './lib/utils'
import { AvPlayerPage } from './pages/avplayer/AvPlayerPage'
import { CrawlerLayout } from './pages/crawler/CrawlerLayout'
import { CrawlerHome } from './pages/crawler/CrawlerHome'
import { TasksPage } from './pages/crawler/TasksPage'
import { TaskDetailsPage } from './pages/crawler/TaskDetailsPage'
import { TaskDetailWindowPage } from './pages/crawler/TaskDetailWindowPage'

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
  const { pathname } = useLocation()
  const onTaskWindow = pathname === '/crawler/tasks-window' || pathname.startsWith('/crawler/tasks-window/')
  // 首次打开任务详情后才挂载详情区；之后切到其它页面保持挂载（hidden），保留各标签的筛选/滚动状态
  const [taskWindowMounted, setTaskWindowMounted] = useState(onTaskWindow)
  useEffect(() => {
    if (onTaskWindow) setTaskWindowMounted(true)
  }, [onTaskWindow])
  return (
    <div className="app-shell flex flex-col overflow-hidden bg-[var(--bg)] text-[var(--text)]">
      <TopNav />
      <div className="flex min-h-0 flex-1">
        {/* 普通页面路由；打开爬虫任务标签页后与任务详情区互斥显示（详情区保持挂载以保留筛选/滚动状态） */}
        <div className={cn('flex min-h-0 min-w-0 flex-1', onTaskWindow && 'hidden')}>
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
              {/* 旧全局去重链接重定向到合并后的去重页 */}
              <Route path="/global-duplicate" element={<Navigate to="/duplicate" replace />} />
            </Route>
            <Route path="/avplayer" element={<AvPlayerPage />} />
            <Route path="/crawler" element={<CrawlerLayout />}>
              <Route index element={<CrawlerHome />} />
              <Route path="tasks" element={<TasksPage />} />
              <Route path="tasks/:taskId" element={<TaskDetailsPage />} />
            </Route>
          </Routes>
        </div>
        {(onTaskWindow || taskWindowMounted) && (
          <div className={cn('flex min-h-0 min-w-0 flex-1', !onTaskWindow && 'hidden')}>
            <TaskDetailWindowPage />
          </div>
        )}
      </div>
      <GlobalToast />
      <OnlinePlayerOverlay />
    </div>
  )
}
// MARKER-2026-09-04-19-40
// MARKER-2026-09-04-19-45
