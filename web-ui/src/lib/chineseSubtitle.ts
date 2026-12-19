/** 中文版本文件判定：沿用项目约定（-C 后缀 / [中文字幕] / 中文字幕 标记）。 */
export function isChineseSubtitleName(nameOrPath: string | null | undefined): boolean {
  if (!nameOrPath) return false
  const name = String(nameOrPath).split(/[\\/]/).pop() || ''
  return /-c\./i.test(name) || /\[中文字幕\]|中文字幕/i.test(name)
}
