import { lazy, type ReactNode } from 'react'
import {
  Trash2,
  Tags,
  FileEdit,
  CopyCheck,
  FolderCheck,
  Clock3,
  PlayCircle,
  Database,
  LayoutDashboard,
  Monitor,
  BarChart3,
  Download,
  ImagePlus,
  Subtitles,
  Settings,
  DatabaseBackup,
  SearchCode,
} from 'lucide-react'

// 路由级懒加载：把各页面拆成独立 chunk，手机经 Tailscale / 慢网络访问时首屏只需加载壳 + 当前页，
// 避免一次性下载整个门户（约 500KB）导致长时间白屏。
const DashboardPage = lazy(() => import('./pages/DashboardPage').then((m) => ({ default: m.DashboardPage })))
const RemoveFolderPage = lazy(() => import('./pages/RemoveFolderPage').then((m) => ({ default: m.RemoveFolderPage })))
const RenamePage = lazy(() => import('./pages/RenamePage').then((m) => ({ default: m.RenamePage })))
const ManualRenamePage = lazy(() => import('./pages/ManualRenamePage').then((m) => ({ default: m.ManualRenamePage })))
const DuplicatePage = lazy(() => import('./pages/DuplicatePage').then((m) => ({ default: m.DuplicatePage })))
const ChooseKeepPage = lazy(() => import('./pages/ChooseKeepPage').then((m) => ({ default: m.ChooseKeepPage })))
const PlayRecentPage = lazy(() => import('./pages/PlayRecentPage').then((m) => ({ default: m.PlayRecentPage })))
const PlayPage = lazy(() => import('./pages/PlayPage').then((m) => ({ default: m.PlayPage })))
const CodePlayPage = lazy(() => import('./pages/CodePlayPage').then((m) => ({ default: m.CodePlayPage })))
const DbPage = lazy(() => import('./pages/DbPage').then((m) => ({ default: m.DbPage })))
const ReportsPage = lazy(() => import('./pages/ReportsPage').then((m) => ({ default: m.ReportsPage })))
const D115Page = lazy(() => import('./pages/D115Page').then((m) => ({ default: m.D115Page })))
const CoverSyncPage = lazy(() => import('./pages/CoverSyncPage').then((m) => ({ default: m.CoverSyncPage })))
const DisplaySwitchPage = lazy(() => import('./pages/DisplaySwitchPage').then((m) => ({ default: m.DisplaySwitchPage })))
const SubtitlePage = lazy(() => import('./pages/SubtitlePage').then((m) => ({ default: m.SubtitlePage })))
const ConfigPage = lazy(() => import('./pages/ConfigPage').then((m) => ({ default: m.ConfigPage })))
const BackupPage = lazy(() => import('./pages/BackupPage').then((m) => ({ default: m.BackupPage })))

export interface PageDef {
  path: string
  title: string
  icon: ReactNode
  element: ReactNode
  dividerBefore?: boolean
  /** 修改文件类功能：服务器/客户端未开启文件控制时隐藏且不注册页面。 */
  requiresFileControl?: boolean
}

export const pages: PageDef[] = [
  { path: '/dashboard', title: '仪表盘', icon: <LayoutDashboard size={17} />, element: <DashboardPage /> },
  { path: '/remove-folder', title: '清理文件夹', icon: <Trash2 size={17} />, element: <RemoveFolderPage />, requiresFileControl: true },
  { path: '/rename', title: '批量重命名', icon: <Tags size={17} />, element: <RenamePage />, requiresFileControl: true },
  { path: '/manual-rename', title: '手动重命名', icon: <FileEdit size={17} />, element: <ManualRenamePage />, requiresFileControl: true },
  { path: '/duplicate', title: '去重', icon: <CopyCheck size={17} />, element: <DuplicatePage />, requiresFileControl: true },
  { path: '/choose-keep', title: '选择保留', icon: <FolderCheck size={17} />, element: <ChooseKeepPage />, requiresFileControl: true },
  { path: '/play-recent', title: '最近播放', icon: <Clock3 size={17} />, element: <PlayRecentPage /> },
  { path: '/play', title: '播放', icon: <PlayCircle size={17} />, element: <PlayPage /> },
  { path: '/code-play', title: '番号播放', icon: <SearchCode size={17} />, element: <CodePlayPage /> },
  { path: '/db', title: '数据库', icon: <Database size={17} />, element: <DbPage /> },
  { path: '/reports', title: '报表', icon: <BarChart3 size={17} />, element: <ReportsPage /> },
  { path: '/d115', title: '115网盘', icon: <Download size={17} />, element: <D115Page /> },
  { path: '/subtitle', title: '字幕生成', icon: <Subtitles size={17} />, element: <SubtitlePage /> },
  { path: '/cover-sync', title: '补封面', icon: <ImagePlus size={17} />, element: <CoverSyncPage /> },
  { path: '/display', title: '显示器切换', icon: <Monitor size={17} />, element: <DisplaySwitchPage /> },
  { path: '/config', title: '配置中心', icon: <Settings size={17} />, element: <ConfigPage />, dividerBefore: true },
  { path: '/backup', title: '备份恢复', icon: <DatabaseBackup size={17} />, element: <BackupPage /> },
]
