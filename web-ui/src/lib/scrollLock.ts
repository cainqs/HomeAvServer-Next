import { useEffect, type RefObject } from 'react'

/**
 * 下拉面板打开时锁住页面的滚动容器，让面板里的列表「独立滚动」。
 *
 * 思路：沿面板向上查找所有可滚动的祖先（通常是 ManageLayout 的 <main className="flex-1
 * overflow-y-auto">），把它们临时设为 overflow:hidden。这样页面被物理冻结、绝不可能被
 * 滚轮带着一起滚；而列表本身仍保留 overflow-y-auto，滚轮落在列表上时走原生滚动（带
 * 惯性、跨浏览器都可靠，不像手动 scrollTop 那样手感生硬 / 在 Safari 上时灵时不灵）。
 *
 * @param containerRef 下拉面板（作为向上查找滚动祖先的起点）
 * @param active        面板是否打开
 */
export function useScrollChainLock<C extends HTMLElement>(
  containerRef: RefObject<C | null>,
  active: boolean,
): void {
  useEffect(() => {
    if (!active) return
    const container = containerRef.current
    if (!container) return

    const locked: Array<{ el: HTMLElement; overflowY: string }> = []
    let node: HTMLElement | null = container.parentElement

    while (node && node !== document.body) {
      const oy = getComputedStyle(node).overflowY
      if ((oy === 'auto' || oy === 'scroll') && node.scrollHeight > node.clientHeight) {
        locked.push({ el: node, overflowY: node.style.overflowY })
        node.style.overflowY = 'hidden'
      }
      node = node.parentElement
    }

    return () => {
      for (const { el, overflowY } of locked) {
        el.style.overflowY = overflowY
      }
    }
  }, [containerRef, active])
}
