import { useEffect } from 'react'
import { useNavigate } from 'react-router-dom'
import { get } from '../../api/client'
import { TaskDetailsPage } from './TaskDetailsPage'
import { cn } from '../../lib/utils'
import { addTaskTab, closeTaskTab, getTaskTabs, setTaskTabMeta, useTaskTabs } from '../../lib/taskTabs'

/**
 * 爬虫任务详情内容区（标签栏显示在主界面顶部 TopNav「脱敏」之后）。
 * 所有打开的标签常驻挂载、仅用 hidden 切换：切标签不丢筛选/去VR/去115/翻页/勾选等本地状态，且各标签保留自己的滚动位置。
 * 兼容旧链接 /crawler/tasks-window?add=<id>&source=&name=。
 */
export function TaskDetailWindowPage() {
  const navigate = useNavigate()
  const { tabs, activeId } = useTaskTabs()

  useEffect(() => {
    const qs = new URLSearchParams(window.location.search)
    const addRaw = qs.get('add')
    if (!addRaw) return
    const id = Number(addRaw)
    if (!Number.isInteger(id) || id <= 0) return
    const source = qs.get('source') || undefined
    const name = qs.get('name') || undefined
    addTaskTab({ id, source, name })
    window.history.replaceState(null, '', window.location.pathname)
    if (!name) {
      get<{ name?: string }>(`/api/tasks/${id}`)
        .then((task) => { if (task?.name) setTaskTabMeta(id, { name: task.name }) })
        .catch(() => {})
    }
  }, [])

  if (tabs.length === 0) {
    return (
      <div className="flex h-full items-center justify-center p-8 text-sm text-[var(--text-muted)]">
        在任务列表点击任务即可在顶部标题栏的标签页中打开详情
      </div>
    )
  }

  return (
    <div className="flex h-full min-h-0 flex-1 flex-col">
      <div className="min-h-0 flex-1 overflow-hidden">
        {tabs.map((tab) => {
          const active = tab.id === activeId
          return (
            <div key={tab.id} className={cn('h-full overflow-y-auto overscroll-y-contain pb-[env(safe-area-inset-bottom)]', !active && 'hidden')}>
              <TaskDetailsPage
                taskId={String(tab.id)}
                taskIds={tab.taskIds}
                embedded
                active={active}
                onDeleted={() => {
                  closeTaskTab(tab.id)
                  if (getTaskTabs().length === 0) navigate('/crawler/tasks')
                }}
              />
            </div>
          )
        })}
      </div>
    </div>
  )
}
