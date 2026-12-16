import type { DupFile } from '../pages/DuplicatePage'

/**
 * WinForms 端 AutoRenameDashSuffix 的对等实现（Web UI 侧，用于 dedup 列表里
 * 每次切换勾选后立即重新计算）。
 *
 * ⚠️ 与后端 `Managers.FileManager.AutoRenameDashSuffix`（WinForms 与 headless 共用）
 * 规则保持一致 —— 改任一处，务必同步另一处（跨语言无法共享代码）。
 *
 * 规则（按优先级）：
 *  1. 如果文件名以 `<code>-<code>` 开头（即 番号 在最前面被拼了两遍），
 *     去掉重复的那个 `<code>-`，比如
 *     `ADN-799-ADN-799 朝…-1.MP4` → `ADN-799 朝…-1.MP4`
 *  2. 否则按 WinForms 行为，剥掉最后一个 `-<整数>` 段，比如
 *     `vdd-100-1.MP4` → `vdd-100.MP4`（remove-folder 撞名后缀）
 *
 * 仅在未 ChangeName 时生效，避免覆盖用户手动改过的名字。
 */
export function autoRenameDashSuffix<T extends Pick<DupFile, 'fullName' | 'name' | 'isDelete' | 'changeName' | 'newFullName'>>(
  files: T[],
  groupCode?: string,
): T[] {
  const kept = files.filter((f) => !f.isDelete)
  if (kept.length !== 1) return files
  const survivor = kept[0]
  if (survivor.changeName) return files

  const lastDot = survivor.name.lastIndexOf('.')
  const nameNoExt = lastDot > 0 ? survivor.name.substring(0, lastDot) : survivor.name
  const ext = lastDot > 0 ? survivor.name.substring(lastDot) : ''
  const dirSep = survivor.fullName.includes('\\') ? '\\' : '/'
  const lastSep = survivor.fullName.lastIndexOf(dirSep)
  const folder = lastSep > 0 ? survivor.fullName.substring(0, lastSep) : ''

  let base = nameNoExt

  // 1) 优先剥前缀重复的番号：<code>-<code>...  →  <code>...
  //    RenameAvs (FileManager.cs) 拼名时把 matchedCode 拼到 title 前，但 JavLibrary / JavBus
  //    的 title 本身就以 番号 开头，所以会出现 ADN-799-ADN-799 标题 这种重号。
  if (groupCode) {
    const dup = `${groupCode}-${groupCode}`
    if (base.startsWith(dup)) {
      base = groupCode + base.substring(dup.length)
    } else {
      // 兼容 groupCode 与 filename 大小写不一致
      const dupLower = dup.toLowerCase()
      if (base.toLowerCase().startsWith(dupLower)) {
        base = base.substring(0, groupCode.length) + base.substring(dup.length)
      }
    }
  }

  // 2) 剥最后一个 -<整数>（remove-folder 撞名后缀）
  const lastDash = base.lastIndexOf('-')
  if (lastDash > 0) {
    const suffix = base.substring(lastDash + 1)
    if (/^\d+$/.test(suffix)) {
      base = base.substring(0, lastDash)
    }
  }

  if (base === nameNoExt) return files

  const newName = `${base}${ext}`
  const newFullName = folder ? `${folder}${dirSep}${newName}` : newName

  return files.map((f) =>
    f.fullName === survivor.fullName
      ? ({ ...f, changeName: true, newFullName } as T)
      : f,
  )
}
