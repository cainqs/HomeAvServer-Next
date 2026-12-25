import { useState, type ReactNode } from 'react'
import {
  BarChart3,
  Calendar,
  Database,
  Download,
  Film,
  HardDrive,
  RefreshCw,
  Tag,
  Users,
} from 'lucide-react'
import { downloadServerFile, post } from '../api/client'
import { useOperation } from '../api/useOperation'
import { Button } from '../components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'
import { formatSize } from '../lib/utils'

interface ReportLine {
  name: string
  count: number
}
interface PrefixLine {
  prefix: string
  files: number
  codes: number
  size: number
}
interface DriveLine {
  letter: string
  files: number
  size: number
}
interface YearLine {
  year: number
  count: number
}
interface BigFileLine {
  name: string
  code: string
  size: number
}
interface LibraryReport {
  generatedAt: string
  totalFiles: number
  uniqueCodes: number
  filesNoCode: number
  filesDbMatched: number
  totalSizeBytes: number
  totalSizeStr: string
  offlineDrives: string[]
  parsedLines: number
  skippedNonVideoLines: number
  byDrive: DriveLine[]
  byFolder: ReportLine[]
  topPrefixes: PrefixLine[]
  topActors: ReportLine[]
  topGenres: ReportLine[]
  topStudios: ReportLine[]
  topPublishers: ReportLine[]
  topDirectors: ReportLine[]
  byReleaseYear: YearLine[]
  largestFiles: BigFileLine[]
}

interface ReportSourceConfig {
  key: 'local' | '115'
  exportSource: 'everything' | '115'
  title: string
  desc: string
  endpoint: string
}

const SOURCES: ReportSourceConfig[] = [
  {
    key: 'local',
    exportSource: 'everything',
    title: '本地报表',
    desc: '数据来源：Redis avfiles 索引 everything（本地盘 keep/fin/removefolder/renamed/download）',
    endpoint: '/api/report/library',
  },
  {
    key: '115',
    exportSource: '115',
    title: '115 网盘报表',
    desc: '数据来源：Redis avfiles 索引 115（115 根目录 AV 文件夹递归扫描）',
    endpoint: '/api/report/115',
  },
]

export function ReportsPage() {
  return (
    <div className="p-6">
      <div>
        <h1 className="text-xl font-semibold">报表</h1>
        <p className="mt-1 text-sm text-[var(--text-muted)]">
          全部基于 Redis 文件索引（后台启动时 + 每 2 小时同步）统计，关联数据库元数据；不再扫描磁盘，也不需上传文件。
        </p>
      </div>

      <div className="mt-6 space-y-8">
        {SOURCES.map((s) => (
          <ReportCard key={s.key} source={s} />
        ))}
      </div>
    </div>
  )
}

function ReportCard({ source }: { source: ReportSourceConfig }) {
  const [opId, setOpId] = useState<string | null>(null)
  const [exporting, setExporting] = useState(false)
  const [exportMsg, setExportMsg] = useState('')
  const [exportError, setExportError] = useState('')
  const op = useOperation(opId)
  const status = op.data?.status
  const report: LibraryReport | null =
    status === 'done' && op.data?.result ? (op.data.result as LibraryReport) : null
  const busy = !!opId && status !== 'done' && status !== 'error'
  const errorMsg = status === 'error' ? (op.data?.error ?? '生成失败') : ''

  async function onGenerate() {
    setOpId(null)
    try {
      const res = await post<{ opId: string; status: string }>(source.endpoint, {})
      setOpId(res.opId)
    } catch (e) {
      alert((e as Error).message)
    }
  }

  async function onExport() {
    setExporting(true)
    setExportMsg('')
    setExportError('')
    try {
      const name = await downloadServerFile(
        `/api/avfiles/export?source=${encodeURIComponent(source.exportSource)}`,
        `homeav-${source.key}-av.csv`,
      )
      setExportMsg(`已导出当前全部明细：${name}`)
    } catch (e) {
      setExportError((e as Error).message)
    } finally {
      setExporting(false)
    }
  }

  return (
    <Card>
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle className="flex items-center gap-2">
              <BarChart3 size={16} /> {source.title}
            </CardTitle>
            <p className="mt-1 text-xs text-[var(--text-muted)]">{source.desc}</p>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="outline" onClick={onExport} disabled={exporting}>
              <Download size={15} /> {exporting ? '导出中…' : '导出明细 CSV'}
            </Button>
            <Button onClick={onGenerate} disabled={busy}>
              <RefreshCw size={15} className={busy ? 'animate-spin' : ''} />
              {busy ? '生成中…' : report ? '重新生成' : '生成报表'}
            </Button>
          </div>
        </div>
      </CardHeader>
      <CardContent>
        {exportMsg && (
          <div className="mb-4 rounded-lg border border-[var(--success)]/30 bg-[var(--success)]/10 px-3 py-2 text-xs text-[var(--text)]">
            {exportMsg}
          </div>
        )}
        {exportError && (
          <div className="mb-4 rounded-lg border border-[var(--danger)]/30 bg-[var(--danger)]/10 px-3 py-2 text-xs text-[var(--danger)]">
            导出失败：{exportError}
          </div>
        )}
        {busy && (
          <div className="flex flex-col items-center gap-3 py-12 text-sm text-[var(--text-muted)]">
            <Spinner className="h-6 w-6" />
            <span>正在读取 Redis 索引并聚合数据库元数据，请稍候…</span>
          </div>
        )}
        {errorMsg && (
          <div className="py-8 text-center text-sm text-[var(--danger)]">
            {errorMsg}
            {op.data?.logs?.map((l, i) => (
              <div key={i} className="mt-1 text-xs text-[var(--text-muted)]">
                {l}
              </div>
            ))}
          </div>
        )}
        {!opId && !report && (
          <div className="py-10 text-center text-sm text-[var(--text-muted)]">点击「生成报表」开始统计</div>
        )}
        {report && <ReportView report={report} />}
      </CardContent>
    </Card>
  )
}

function ReportView({ report }: { report: LibraryReport }) {
  return (
    <div className="space-y-6">
      {/* KPI 卡片 */}
      <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-6">
        <Stat label="AV 文件总数" value={report.totalFiles.toLocaleString()} icon={<Film size={16} />} />
        <Stat label="唯一番号数" value={report.uniqueCodes.toLocaleString()} icon={<Tag size={16} />} />
        <Stat label="总文件大小" value={report.totalSizeStr} icon={<HardDrive size={16} />} />
        <Stat label="无番号文件" value={report.filesNoCode.toLocaleString()} icon={<BarChart3 size={16} />} />
        <Stat
          label="DB 命中文件"
          value={`${report.filesDbMatched.toLocaleString()}/${report.totalFiles.toLocaleString()}`}
          icon={<Database size={16} />}
        />
        <Stat label="来源目录数" value={report.byFolder.length.toLocaleString()} icon={<HardDrive size={16} />} />
      </div>

      <div className="grid grid-cols-1 gap-6 xl:grid-cols-3">
        {/* 数量最多的番号 */}
        <Section title="数量最多的番号前缀（前 50）" subtitle={`生成于 ${report.generatedAt}`} icon={<Tag size={15} />}>
          <PrefixTable rows={report.topPrefixes} />
        </Section>

        {/* 数量最多的演员 */}
        <Section title="AV 数量最多的演员（前 50）" icon={<Users size={15} />}>
          <RankList rows={report.topActors} />
        </Section>

        {/* 类型最多 */}
        <Section title="出现最多的类型（前 50）" icon={<Tag size={15} />}>
          <RankList rows={report.topGenres} />
        </Section>

        {/* 制作商 */}
        <Section title="top 制作商（前 50）" icon={<Database size={15} />}>
          <RankList rows={report.topStudios} />
        </Section>

        {/* 发行商 */}
        <Section title="top 发行商（前 50）" icon={<Database size={15} />}>
          <RankList rows={report.topPublishers} />
        </Section>

        {/* 导演 */}
        <Section title="top 导演（前 50）" icon={<Users size={15} />}>
          <RankList rows={report.topDirectors} />
        </Section>
      </div>

      <div className="grid grid-cols-1 gap-6 xl:grid-cols-3">
        {/* 按发行年份 */}
        <Section title="按发行年份分布" icon={<Calendar size={15} />}>
          <RankList rows={report.byReleaseYear.map((y) => ({ name: `${y.year} 年`, count: y.count }))} />
        </Section>

        {/* 按盘（仅本地报表） */}
        {report.byDrive.length > 0 && (
          <Section title="按盘分布" icon={<HardDrive size={15} />}>
            <div className="space-y-2">
              {report.byDrive.map((d) => (
                <div
                  key={d.letter}
                  className="flex items-center justify-between border-b border-[var(--border)] py-1.5 text-sm last:border-0"
                >
                  <span className="font-medium">{d.letter}</span>
                  <span className="text-[var(--text-muted)]">
                    {d.files.toLocaleString()} 个 · {formatSize(d.size)}
                  </span>
                </div>
              ))}
            </div>
          </Section>
        )}

        {/* 按目录 */}
        <Section title="按目录分布" icon={<HardDrive size={15} />}>
          <div className="space-y-2">
            {report.byFolder.map((f) => (
              <div
                key={f.name}
                className="flex items-center justify-between gap-2 border-b border-[var(--border)] py-1.5 text-sm last:border-0"
              >
                <span className="min-w-0 truncate text-[var(--text-muted)]" title={f.name}>
                  {f.name}
                </span>
                <span className="shrink-0">{f.count.toLocaleString()}</span>
              </div>
            ))}
          </div>
        </Section>

        {/* 最大文件 */}
        {report.largestFiles.length > 0 && (
          <Section title="最大的 20 个文件" icon={<Film size={15} />}>
            <div className="space-y-2">
              {report.largestFiles.map((f, i) => (
                <div key={i} className="border-b border-[var(--border)] py-1.5 text-sm last:border-0">
                  <div className="flex items-center justify-between gap-2">
                    <span
                      className="max-w-[70%] truncate text-[var(--text-muted)]"
                      title={`${f.code || '无番号'} · ${f.name}`}
                    >
                      {f.code || <em>无番号</em>} · {f.name}
                    </span>
                    <span className="shrink-0">{formatSize(f.size)}</span>
                  </div>
                </div>
              ))}
            </div>
          </Section>
        )}
      </div>
    </div>
  )
}

function Stat({
  label,
  value,
  icon,
  warn,
}: {
  label: string
  value: string
  icon: ReactNode
  warn?: boolean
}) {
  return (
    <Card className="p-4">
      <div className="flex items-center gap-2 text-xs text-[var(--text-muted)]">
        <span className={warn ? 'text-[var(--danger)]' : 'text-[var(--accent)]'}>{icon}</span>
        <span>{label}</span>
      </div>
      <div className={`mt-2 text-lg font-semibold ${warn ? 'text-[var(--danger)]' : ''}`}>{value}</div>
    </Card>
  )
}

function Section({
  title,
  subtitle,
  icon,
  children,
}: {
  title: string
  subtitle?: string
  icon: ReactNode
  children: ReactNode
}) {
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-2">
          {icon}
          {title}
        </CardTitle>
        {subtitle && <p className="mt-0.5 text-xs text-[var(--text-muted)]">{subtitle}</p>}
      </CardHeader>
      <CardContent className="max-h-[28rem] overflow-y-auto">{children}</CardContent>
    </Card>
  )
}

/** 排名列表：名称 + 计数 + 相对条长（以该组最大值为基准） */
function RankList({ rows }: { rows: ReportLine[] }) {
  const max = rows.length ? Math.max(...rows.map((r) => r.count)) : 0
  return (
    <div className="space-y-1">
      {rows.map((r, i) => (
        <div key={`${r.name}-${i}`} className="flex items-center gap-2 text-sm">
          <span className="w-5 shrink-0 text-right text-xs text-[var(--text-muted)]">{i + 1}</span>
          <div className="h-4 min-w-0 flex-1 overflow-hidden rounded bg-[var(--bg-hover)]">
            <div
              className="flex h-full items-center rounded bg-[var(--accent-soft)]"
              style={{ width: `${max ? Math.round((r.count / max) * 100) : 0}%` }}
            >
              <span className="truncate px-2 text-xs text-[var(--text)]" title={r.name}>
                {r.name}
              </span>
            </div>
          </div>
          <span className="w-8 shrink-0 text-right text-xs text-[var(--text-muted)]">{r.count}</span>
        </div>
      ))}
    </div>
  )
}

/** 番号前缀排行：前缀 + 文件数 + 独立番号数 + 大小 */
function PrefixTable({ rows, showSize = true }: { rows: PrefixLine[]; showSize?: boolean }) {
  return (
    <div className="space-y-1">
      {rows.map((r, i) => (
        <div key={r.prefix} className="flex items-center gap-2 text-sm">
          <span className="w-5 shrink-0 text-right text-xs text-[var(--text-muted)]">{i + 1}</span>
          <span className="w-20 shrink-0 truncate font-medium text-[var(--accent)]" title={r.prefix}>
            {r.prefix}
          </span>
          <span className="w-10 shrink-0 text-right text-xs">{r.files}</span>
          <span className="w-16 shrink-0 text-right text-xs text-[var(--text-muted)]">{r.codes} 番号</span>
          {showSize && (
            <span className="min-w-0 flex-1 text-right text-xs text-[var(--text-muted)]">
              {formatSize(r.size)}
            </span>
          )}
        </div>
      ))}
    </div>
  )
}
