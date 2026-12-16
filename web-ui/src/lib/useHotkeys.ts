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
    function onKeyDown(e: KeyboardEvent) {
      const target = e.target as HTMLElement | null
      if (isTextEditingTarget(target)) return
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
