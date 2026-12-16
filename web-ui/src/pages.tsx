import type { ReactNode } from 'react'
import {
  Trash2,
  Tags,
  FileEdit,
  CopyCheck,
  Globe2,
  FolderCheck,
  HardDrive,
  Clock3,
  PlayCircle,
  SearchCode,
  Database,
  Zap,
  LayoutDashboard,
  Monitor,
  BarChart3,
  Download,
  ImagePlus,
  Subtitles,
  Settings,
} from 'lucide-react'
import { DashboardPage } from './pages/DashboardPage'
import { DrivesPage } from './pages/DrivesPage'
import { RemoveFolderPage } from './pages/RemoveFolderPage'
import { RenamePage } from './pages/RenamePage'
import { ManualRenamePage } from './pages/ManualRenamePage'
import { DuplicatePage } from './pages/DuplicatePage'
import { GlobalDuplicatePage } from './pages/GlobalDuplicatePage'
import { ChooseKeepPage } from './pages/ChooseKeepPage'
import { PlayRecentPage } from './pages/PlayRecentPage'
import { PlayPage } from './pages/PlayPage'
import { CodePlayPage } from './pages/CodePlayPage'
import { DbPage } from './pages/DbPage'
import { ReportsPage } from './pages/ReportsPage'
import { OpenClashPage } from './pages/OpenClashPage'
import { D115Page } from './pages/D115Page'
import { CoverSyncPage } from './pages/CoverSyncPage'
import { DisplaySwitchPage } from './pages/DisplaySwitchPage'
import { SubtitlePage } from './pages/SubtitlePage'
import { SetupPage } from './pages/SetupPage'

export interface PageDef {
  path: string
  title: string
  icon: ReactNode
  element: ReactNode
}

export const pages: PageDef[] = [
  { path: '/dashboard', title: '仪表盘', icon: <LayoutDashboard size={17} />, element: <DashboardPage /> },
  { path: '/drives', title: '驱动器', icon: <HardDrive size={17} />, element: <DrivesPage /> },
  { path: '/remove-folder', title: '清理文件夹', icon: <Trash2 size={17} />, element: <RemoveFolderPage /> },
  { path: '/rename', title: '批量重命名', icon: <Tags size={17} />, element: <RenamePage /> },
  { path: '/manual-rename', title: '手动重命名', icon: <FileEdit size={17} />, element: <ManualRenamePage /> },
  { path: '/duplicate', title: '去重', icon: <CopyCheck size={17} />, element: <DuplicatePage /> },
  { path: '/global-duplicate', title: '全局去重', icon: <Globe2 size={17} />, element: <GlobalDuplicatePage /> },
  { path: '/choose-keep', title: '选择保留', icon: <FolderCheck size={17} />, element: <ChooseKeepPage /> },
  { path: '/play-recent', title: '最近播放', icon: <Clock3 size={17} />, element: <PlayRecentPage /> },
  { path: '/play', title: '播放', icon: <PlayCircle size={17} />, element: <PlayPage /> },
  { path: '/code-play', title: '番号播放', icon: <SearchCode size={17} />, element: <CodePlayPage /> },
  { path: '/db', title: '数据库', icon: <Database size={17} />, element: <DbPage /> },
  { path: '/reports', title: '报表', icon: <BarChart3 size={17} />, element: <ReportsPage /> },
  { path: '/openclash', title: 'OpenClash', icon: <Zap size={17} />, element: <OpenClashPage /> },
  { path: '/d115', title: '115下载', icon: <Download size={17} />, element: <D115Page /> },
  { path: '/cover-sync', title: '补封面', icon: <ImagePlus size={17} />, element: <CoverSyncPage /> },
  { path: '/display', title: '显示器切换', icon: <Monitor size={17} />, element: <DisplaySwitchPage /> },
  { path: '/subtitle', title: '字幕生成', icon: <Subtitles size={17} />, element: <SubtitlePage /> },
  { path: '/setup', title: '初始化向导', icon: <Settings size={17} />, element: <SetupPage /> },
]
