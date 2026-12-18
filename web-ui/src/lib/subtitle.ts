import { post } from '../api/client'
import { showGlobalToast } from './toast'

/** 提交一部本地 AV 到字幕生成队列（后端保证同时只允许一个字幕任务）。 */
export async function generateSubtitle(filePath: string): Promise<boolean> {
  if (!filePath) return false
  try {
    const res = await post<{ ok?: boolean; opId?: string; video?: string; queued?: boolean; position?: number; error?: string; msg?: string }>(
      '/api/subtitle/generate',
      { path: filePath },
    )
    if (res?.ok) {
      const name = res.video || filePath.split(/[\\/]/).pop() || filePath
      showGlobalToast(res.queued
        ? `已加入字幕队列（第 ${res.position ?? '?'} 位）：${name}`
        : `已开始生成字幕：${name}`, true)
      return true
    }
    const msg = res?.error || res?.msg || '字幕生成启动失败'
    showGlobalToast(msg, false)
    return false
  } catch (e) {
    const raw = (e as Error)?.message || '字幕生成启动失败'
    const msg = raw.includes('已有字幕') ? '已有字幕生成任务在运行中，请等待完成后再提交' : raw
    showGlobalToast(msg, false)
    return false
  }
}
