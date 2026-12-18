import { useEffect, useRef, useState } from 'react'
import { post } from '../api/client'
import { useOperation } from '../api/useOperation'
import { FolderPicker } from '../components/FolderPicker'
import { OperationProgress } from '../components/OperationProgress'
import { Button } from '../components/ui/button'
import { Card, CardContent } from '../components/ui/card'
import { Spinner } from '../components/ui/spinner'

interface CleanupGroup {
  code: string
  dir: string
  baseStem: string
  subtitleFile: string
  normalFiles: string[]
  baseCoverExists: boolean
  subtitleCoverExists: boolean
}

export function SubtitleCleanupPanel() {
  const [path, setPath] = useState('')
  const [isGlobal, setIsGlobal] = useState(false)
  const [groups, setGroups] = useState<CleanupGroup[]>([])
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [scanning, setScanning] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const [cleanOpId, setCleanOpId] = useState<string | null>(null)
  const finishedOpRef = useRef<string | null>(null)
  const opQuery = useOperation(cleanOpId)
  const opStatus = opQuery.data?.status

  useEffect(() => {
    if (!cleanOpId) return
    if (opStatus === 'done' || opStatus === 'error') {
      if (finishedOpRef.current === cleanOpId) return
      finishedOpRef.current = cleanOpId
      setCleanOpId(null)
      if (opStatus === 'done') {
        setNotice('清理完成，正在重新扫描…')
        void onScan()
      } else {
        setError('清理失败（详情见上方日志）')
      }
    }
  }, [opStatus, cleanOpId])

  const keyOf = (g: CleanupGroup) => `${g.dir}||${g.baseStem}`

  async function onScan() {
    if (!isGlobal && !path) return
    setScanning(true)
    setError('')
    setNotice('')
    setGroups([])
    setSelected(new Set())
    try {
      const res = await post<{ ok: boolean; groups?: CleanupGroup[] }>('/api/duplicate/subtitle-scan', {
        path: isGlobal ? undefined : path,
        allDrives: isGlobal,
      })
      const list = res.groups ?? []
      setGroups(list)
      setSelected(new Set(list.map(keyOf)))
      if (list.length === 0) setNotice('未发现同目录内同时存在 -C 字幕版和普通版的视频')
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setScanning(false)
    }
  }

  async function onClean() {
    const chosen = groups.filter((g) => selected.has(keyOf(g)))
    if (chosen.length === 0) return
    setError('')
    setNotice('')
    setCleanOpId(null)
    finishedOpRef.current = null
    try {
      const res = await post<{ opId: string }>('/api/duplicate/subtitle-clean', { groups: chosen })
      setCleanOpId(res.opId)
    } catch (e) {
      setError((e as Error).message)
    }
  }

  function toggle(key: string) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (next.has(key)) next.delete(key)
      else next.add(key)
      return next
    })
  }

  return (
    <div>
      <p className="text-sm text-[var(--text-muted)]">
        查找同一目录下同时存在 <code>-C</code> 字幕版和普通版的视频；清理时先把普通版封面复制为 <code>-C</code> 同名封面，再把普通版视频及其封面移入同目录 <code>.trash/</code> 回收站（不永久删除）。
      </p>

      <Card className="mt-4">
        <CardContent className="flex flex-wrap items-center gap-2 pt-5">
          <label className="flex cursor-pointer select-none items-center gap-1.5 text-sm text-[var(--text-muted)]">
            <input
              type="checkbox"
              className="accent-[var(--accent)]"
              checked={isGlobal}
              onChange={(e) => { setIsGlobal(e.target.checked); setGroups([]); setSelected(new Set()); setError(''); setNotice('') }}
            />
            全部（所有驱动器）
          </label>
          {!isGlobal && <FolderPicker value={path} onChange={setPath} />}
          <Button onClick={() => void onScan()} disabled={scanning || (!isGlobal && !path)}>
            {scanning ? '扫描中...' : isGlobal ? '扫描全部驱动器' : '扫描'}
          </Button>
          <Button variant="danger" onClick={() => void onClean()} disabled={!!cleanOpId || selected.size === 0}>
            {cleanOpId ? '清理中...' : `清理选中（${selected.size}）`}
          </Button>
        </CardContent>
      </Card>

      {error && <p className="mt-3 text-sm text-[var(--danger)]">{error}</p>}
      {notice && <p className="mt-3 text-sm text-[var(--text-muted)]">{notice}</p>}
      {scanning && <div className="mt-4 flex justify-center"><Spinner className="h-6 w-6" /></div>}
      {cleanOpId && <div className="mt-4"><OperationProgress opId={cleanOpId} /></div>}

      {groups.length > 0 && (
        <p className="mt-4 text-sm text-[var(--text-muted)]">共 {groups.length} 组，将清理普通版 {groups.reduce((a, g) => a + g.normalFiles.length, 0)} 个</p>
      )}

      <div className="mt-4 space-y-3">
        {groups.map((g) => {
          const key = keyOf(g)
          const checked = selected.has(key)
          return (
            <Card key={key}>
              <CardContent className="flex items-start gap-3 py-3">
                <input type="checkbox" checked={checked} onChange={() => toggle(key)} className="mt-1 accent-[var(--accent)]" />
                <div className="min-w-0 flex-1 text-sm">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="font-semibold text-[var(--accent)]">{g.code || g.baseStem}</span>
                    <span className="truncate text-xs text-[var(--text-muted)]" title={g.dir}>{g.dir}</span>
                  </div>
                  <p className="mt-1 text-xs text-emerald-400">保留字幕版：{g.subtitleFile.split(/[\\/]/).pop()}</p>
                  {g.normalFiles.map((f) => (
                    <p key={f} className="text-xs text-[var(--danger)] line-through">移入回收站：{f.split(/[\\/]/).pop()}</p>
                  ))}
                  <p className="mt-1 text-[11px] text-[var(--text-muted)]">
                    {g.baseCoverExists && !g.subtitleCoverExists
                      ? `封面：将复制 ${g.baseStem}.jpg → ${g.baseStem}-C.jpg`
                      : g.baseCoverExists
                        ? '封面：-C 封面已存在，普通版封面移入回收站'
                        : '封面：无同名 jpg，删除普通版后可由补封面处理'}
                  </p>
                </div>
              </CardContent>
            </Card>
          )
        })}
      </div>
    </div>
  )
}
