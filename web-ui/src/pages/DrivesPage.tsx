import { useCallback, useEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { AlertTriangle, Folder, HardDrive, Plus, Save, Trash2, X } from 'lucide-react'
import { get, put } from '../api/client'
import { cn } from '../lib/utils'
import { Button } from '../components/ui/button'
import { Card } from '../components/ui/card'
import { FolderPicker } from '../components/FolderPicker'
import { Input } from '../components/ui/input'
import { Spinner } from '../components/ui/spinner'

interface ManagedDrive {
  letter: string
  mountPath: string
  folders: string[]
  /** 挂载路径当前是否可访问（Directory.Exists，随符号链接解析）。旧 server 无此字段 = undefined，不告警。 */
  mountPathExists?: boolean
}

interface DrivesConfig {
  drives: ManagedDrive[]
  configFile: string
}

interface BrowseItem {
  name: string
  path: string
  hasChildren: boolean
}
interface BrowseResult {
  current: string | null
  parent: string | null
  items: BrowseItem[]
}

/**
 * 单个驱动器内的文件夹区块：chips + 真实子目录选择器。
 * 文件夹只能是该挂载路径下真实存在的顶层子目录（通过 /api/browse 列出），
 * 不允许手动输入文字；已选但目录里已不存在的文件夹会标红提示。
 */
function DriveFolders({
  mountPath,
  folders,
  onAdd,
  onRemove,
}: {
  mountPath: string
  folders: string[]
  onAdd: (name: string) => void
  onRemove: (idx: number) => void
}) {
  const [open, setOpen] = useState(false)
  const [openUp, setOpenUp] = useState(false)
  const [panelMaxHeight, setPanelMaxHeight] = useState(320)
  const pickerRef = useRef<HTMLDivElement>(null)

  // 与 FolderPicker 相同的策略：面板 max-height 限制在视口内，
  // 列表 flex-1 自适应——内容少时一次展示齐全，多时只在列表内滚动。
  function measure() {
    const el = pickerRef.current
    if (!el) return
    const r = el.getBoundingClientRect()
    const spaceBelow = window.innerHeight - r.bottom
    const spaceAbove = r.top
    if (spaceBelow < 200 && spaceAbove > spaceBelow) {
      setOpenUp(true)
      setPanelMaxHeight(Math.max(96, spaceAbove - 12))
    } else {
      setOpenUp(false)
      setPanelMaxHeight(Math.max(96, spaceBelow - 12))
    }
  }

  function togglePicker() {
    if (!open) {
      // 靠下时向上展开，避免面板超出视口被裁切
      measure()
    }
    setOpen((o) => !o)
  }

  const { data, isLoading } = useQuery({
    queryKey: ['browse', mountPath],
    queryFn: () => get<BrowseResult>(`/api/browse?path=${encodeURIComponent(mountPath)}`),
    enabled: !!mountPath,
  })

  // 点击空白处或按 Esc 关闭选择器
  useEffect(() => {
    if (!open) return
    function onDown(e: MouseEvent) {
      if (pickerRef.current && !pickerRef.current.contains(e.target as Node)) {
        setOpen(false)
      }
    }
    function onKey(e: KeyboardEvent) {
      if (e.key === 'Escape') setOpen(false)
    }
    function onResize() {
      measure()
    }
    document.addEventListener('mousedown', onDown)
    document.addEventListener('keydown', onKey)
    window.addEventListener('resize', onResize)
    return () => {
      document.removeEventListener('mousedown', onDown)
      document.removeEventListener('keydown', onKey)
      window.removeEventListener('resize', onResize)
    }
  }, [open])

  const items = data?.items ?? []
  // macOS/Windows 文件系统默认大小写不敏感，统一小写比对，
  // 避免「keep」与磁盘上的「Keep」被误判为缺失、并重复出现在可选列表里。
  const itemNamesLower = new Set(items.map((it) => it.name.toLowerCase()))
  const foldersLower = new Set(folders.map((f) => f.toLowerCase()))
  // 目录信息加载完成后才判定缺失，避免加载中误报
  const missing = data ? folders.filter((f) => !itemNamesLower.has(f.toLowerCase())) : []
  const available = items.filter((it) => !foldersLower.has(it.name.toLowerCase()))

  return (
    <div className="space-y-2 pl-1">
      {/* 已添加文件夹 chips */}
      <div className="flex flex-wrap items-center gap-1.5">
        {folders.length === 0 && (
          <span className="text-xs text-[var(--text-muted)]">还没有文件夹</span>
        )}
        {folders.map((f, fi) => {
          const gone = data ? !itemNamesLower.has(f.toLowerCase()) : false
          return (
            <span
              key={`${f}-${fi}`}
              className="inline-flex items-center gap-1 rounded-full border border-[var(--border)] bg-[var(--bg-hover)] px-2.5 py-0.5 text-xs"
            >
              {f}
              {gone && (
                <AlertTriangle size={12} className="text-[var(--danger)]" aria-label="文件夹不存在" />
              )}
              <button
                type="button"
                onClick={() => onRemove(fi)}
                title="移除"
                className="text-[var(--text-muted)] hover:text-[var(--danger)]"
              >
                <X size={12} />
              </button>
            </span>
          )
        })}
        {missing.length > 0 && (
          <span className="text-xs text-[var(--danger)]">
            {missing.length} 个文件夹不存在，请移除
          </span>
        )}
      </div>

      {/* 选择文件夹（仅列出真实存在的子目录） */}
      <div className="relative" ref={pickerRef}>
        <Button variant="secondary" size="sm" onClick={togglePicker}>
          <Folder size={14} /> 选择文件夹
        </Button>

        {open && (
          <div
            className={cn(
              'absolute z-20 flex w-full max-w-xs flex-col rounded-lg border border-[var(--border)] bg-[var(--bg-card)] shadow-xl',
              openUp ? 'bottom-full mb-1' : 'mt-1',
            )}
            style={{ maxHeight: panelMaxHeight }}
          >
            <div className="min-h-0 flex-1 overflow-y-auto overscroll-contain">
              {isLoading && (
                <div className="flex justify-center py-4">
                  <Spinner className="h-5 w-5" />
                </div>
              )}
              {!isLoading && available.length === 0 && (
                <div className="px-3 py-4 text-center text-xs text-[var(--text-muted)]">
                  {items.length === 0 ? '该挂载路径下无子目录' : '所有子目录都已添加'}
                </div>
              )}
              {!isLoading &&
                available.map((it) => (
                  <button
                    key={it.path}
                    type="button"
                    className="flex w-full items-center gap-2 px-3 py-1.5 text-left text-sm hover:bg-[var(--bg-hover)]"
                    onClick={() => {
                      onAdd(it.name)
                      setOpen(false)
                    }}
                  >
                    <Folder size={14} className="shrink-0 text-[var(--warn)]" />
                    <span className="truncate">{it.name}</span>
                  </button>
                ))}
            </div>
          </div>
        )}
      </div>
    </div>
  )
}

export function DrivesPage() {
  const [configFile, setConfigFile] = useState('')
  const [draft, setDraft] = useState<ManagedDrive[]>([])
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const [toast, setToast] = useState('')
  const [dirty, setDirty] = useState(false)

  // 添加驱动器表单
  const [addingDrive, setAddingDrive] = useState(false)
  const [newLetter, setNewLetter] = useState('')
  const [newMountPath, setNewMountPath] = useState('')

  const showToast = (msg: string) => {
    setToast(msg)
    window.setTimeout(() => setToast(''), 2200)
  }

  const load = useCallback(async () => {
    setLoading(true)
    setError('')
    try {
      const res = await get<DrivesConfig>('/api/drives-config')
      setDraft(res.drives ?? [])
      setConfigFile(res.configFile ?? '')
      setDirty(false)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => {
    load()
  }, [load])

  function commitNewDrive() {
    const letter = newLetter.trim()
    const mountPath = newMountPath.trim()
    if (!letter || !mountPath) {
      showToast('盘符和挂载路径都不能为空')
      return
    }
    if (draft.some((d) => d.mountPath === mountPath)) {
      showToast('该挂载路径已存在')
      return
    }
    setDraft((prev) => [...prev, { letter, mountPath, folders: [] }])
    setNewLetter('')
    setNewMountPath('')
    setAddingDrive(false)
    setDirty(true)
  }

  function removeDrive(i: number) {
    setDraft((prev) => prev.filter((_, idx) => idx !== i))
    setDirty(true)
  }

  function changeDrive(i: number, patch: Partial<ManagedDrive>) {
    setDraft((prev) => prev.map((d, idx) => (idx === i ? { ...d, ...patch } : d)))
    setDirty(true)
  }

  function addFolder(i: number, name: string) {
    const n = name.trim()
    if (!n) return
    setDraft((prev) =>
      prev.map((d, idx) =>
        idx === i && !d.folders.includes(n) ? { ...d, folders: [...d.folders, n] } : d,
      ),
    )
    setDirty(true)
  }

  function removeFolder(i: number, folderIdx: number) {
    setDraft((prev) =>
      prev.map((d, idx) =>
        idx === i ? { ...d, folders: d.folders.filter((_, fi) => fi !== folderIdx) } : d,
      ),
    )
    setDirty(true)
  }

  async function save() {
    if (draft.some((d) => !d.letter.trim() || !d.mountPath.trim())) {
      setError('存在盘符或挂载路径为空的驱动器')
      return
    }
    setSaving(true)
    setError('')
    try {
      await put('/api/drives-config', { drives: draft })
      showToast('已保存，后台重扫中…')
      setDirty(false)
      setTimeout(() => load(), 800)
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSaving(false)
    }
  }

  return (
    <div className="flex h-full flex-col overflow-y-auto">
      {/* 顶部栏 */}
      <div className="flex flex-wrap items-center gap-3 border-b border-[var(--border)] bg-[var(--bg-card)] px-4 py-2.5">
        <h1 className="text-base font-semibold">驱动器</h1>
        <p className="min-w-0 text-xs text-[var(--text-muted)]">按驱动器分组管理要搜索的文件夹（本地扫描 + AvPlayer 共用）</p>
        <div className="ml-auto flex gap-2">
          <Button variant="outline" onClick={() => setAddingDrive(true)} disabled={addingDrive}>
            <Plus size={15} /> 添加驱动器
          </Button>
          <Button onClick={save} disabled={saving || !dirty}>
            <Save size={15} /> {saving ? '保存中…' : '保存'}
          </Button>
        </div>
      </div>

      <div className="mx-auto w-full max-w-3xl px-4 py-6">
        {error && (
          <p className="mb-4 rounded-lg border border-[var(--danger)]/30 bg-[var(--danger)]/10 px-3 py-2 text-sm text-[var(--danger)]">
            {error}
          </p>
        )}

        {loading ? (
          <div className="flex justify-center py-12">
            <Spinner className="h-6 w-6" />
          </div>
        ) : (
          <>
            {configFile && (
              <p className="mb-4 break-all text-[11px] text-[var(--text-muted)]">
                配置文件：<code className="rounded bg-[var(--bg-hover)] px-1 py-0.5">{configFile}</code>
              </p>
            )}

            {/* 添加驱动器表单 */}
            {addingDrive && (
              <Card className="mb-3 px-3 py-3">
                <div className="flex flex-col gap-2">
                  <div className="flex items-center gap-2">
                    <Input
                      value={newLetter}
                      onChange={(e) => setNewLetter(e.target.value)}
                      placeholder="盘符，如 G"
                      className="w-28"
                    />
                    <FolderPicker
                      value={newMountPath}
                      onChange={setNewMountPath}
                      placeholder="选择或输入挂载路径"
                    />
                  </div>
                  <div className="flex justify-end gap-2">
                    <Button
                      variant="outline"
                      onClick={() => {
                        setAddingDrive(false)
                        setNewLetter('')
                        setNewMountPath('')
                      }}
                    >
                      取消
                    </Button>
                    <Button onClick={commitNewDrive} disabled={!newLetter.trim() || !newMountPath.trim()}>
                      <Plus size={15} /> 加入列表
                    </Button>
                  </div>
                </div>
              </Card>
            )}

            {/* 驱动器列表 */}
            <div className="space-y-3">
              {draft.map((d, i) => (
                <Card key={`${d.mountPath}-${i}`} className="px-3 py-3">
                  <div className="space-y-2">
                    {/* 盘符 + 挂载路径 */}
                    <div className="flex items-center gap-2">
                      <div className="flex items-center gap-1.5">
                        <HardDrive size={15} className="shrink-0 text-[var(--accent)]" />
                        <Input
                          value={d.letter}
                          onChange={(e) => changeDrive(i, { letter: e.target.value })}
                          className="w-16 text-center font-semibold"
                          title="盘符"
                        />
                      </div>
                      <FolderPicker
                        value={d.mountPath}
                        onChange={(v) => changeDrive(i, { mountPath: v })}
                        placeholder="挂载路径"
                      />
                      <Button
                        variant="ghost"
                        size="sm"
                        onClick={() => removeDrive(i)}
                        title="删除该驱动器"
                      >
                        <Trash2 size={15} className="text-[var(--danger)]" />
                      </Button>
                    </div>

                    {/* 挂载路径失效（盘重新挂载 / 符号链接漂移）时，先给出明确告警 */}
                    {d.mountPathExists === false && (
                      <div className="flex items-center gap-1.5 rounded-md border border-[var(--danger)]/30 bg-[var(--danger)]/10 px-2.5 py-1.5 text-xs text-[var(--danger)]">
                        <AlertTriangle size={13} className="shrink-0" />
                        挂载路径不存在或符号链接失效，请检查 / 重指（如 ~/mnt/{d.letter}）
                      </div>
                    )}

                    {/* 文件夹（真实子目录选择，不允许输入文字） */}
                    <DriveFolders
                      mountPath={d.mountPath}
                      folders={d.folders}
                      onAdd={(name) => addFolder(i, name)}
                      onRemove={(fi) => removeFolder(i, fi)}
                    />
                  </div>
                </Card>
              ))}
              {draft.length === 0 && !addingDrive && (
                <p className="py-10 text-center text-sm text-[var(--text-muted)]">
                  还没有驱动器，点上方"添加驱动器"
                </p>
              )}
            </div>

            {dirty && <p className="mt-4 text-xs text-[var(--warn)]">有未保存的改动</p>}
          </>
        )}

        {toast && (
          <div className="fixed bottom-6 left-1/2 z-50 -translate-x-1/2 rounded-lg bg-[var(--accent)] px-4 py-2 text-sm text-white shadow-lg">
            {toast}
          </div>
        )}
      </div>
    </div>
  )
}
