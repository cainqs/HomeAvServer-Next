import { useEffect, useRef } from 'react'

/**
 * Registers global keyboard shortcuts (ignored while typing in an input/textarea).
 * Handlers are keyed by `event.key` (e.g. ' ' for space, 'Delete', 'Backspace').
 */
export function useHotkeys(
  handlers: Record<string, (e: KeyboardEvent) => void>,
  enabled = true,
) {
  const ref = useRef(handlers)
  ref.current = handlers

  useEffect(() => {
    if (!enabled) return
    function isTextEditingTarget(target: HTMLElement | null): boolean {
      if (!target) return false
      if (target.isContentEditable) return true
      if (target.tagName === 'TEXTAREA') return true
      if (target.tagName === 'INPUT') {
        const type = ((target as HTMLInputElement).type || 'text').toLowerCase()
        return !['checkbox', 'radio', 'button', 'submit', 'reset', 'file', 'range', 'color'].includes(type)
      }
      return false
    }
    function isInteractiveTarget(target: HTMLElement | null): boolean {
      if (!target) return false
      const tag = target.tagName
      if (tag === 'BUTTON' || tag === 'A' || tag === 'SELECT' || tag === 'SUMMARY' || tag === 'INPUT' || tag === 'TEXTAREA') return true
      const role = (target.getAttribute('role') || '').toLowerCase()
      if (['button', 'link', 'tab', 'checkbox', 'switch', 'menuitem', 'option'].includes(role)) return true
      return false
    }
    function onKeyDown(e: KeyboardEvent) {
      // 不劫持系统/浏览器组合键（⌘/Ctrl/Alt）
      if (e.ctrlKey || e.metaKey || e.altKey) return
      // 输入法组合输入中不触发
      if (e.isComposing || e.keyCode === 229) return
      // 确认弹窗等模态框打开时，不触发页面快捷键（交给弹窗自己处理 Enter/Escape）
      if (document.querySelector('[role="dialog"][aria-modal="true"]')) return
      const target = e.target as HTMLElement | null
      const isPagingKey = e.key === 'PageUp' || e.key === 'PageDown'
      // 输入框聚焦时：除翻页键外不触发页面快捷键（翻页键仍交给分页页面处理）
      if (isTextEditingTarget(target) && !isPagingKey) return
      // 回车交给当前聚焦的交互组件（按钮/链接/输入等）原生处理
      if (e.key === 'Enter' && isInteractiveTarget(target)) return
      const handler = ref.current[e.key] || (e.code === 'Space' || e.key === 'Spacebar' ? ref.current[' '] : undefined)
      if (handler) {
        e.preventDefault()
        e.stopPropagation()
        handler(e)
      }
    }
    window.addEventListener('keydown', onKeyDown, true)
    return () => window.removeEventListener('keydown', onKeyDown, true)
  }, [enabled])
}
