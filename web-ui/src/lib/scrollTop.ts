/** 翻页后自动回到页面最上方（管理台滚动容器通常为 main；兼容窗口滚动与其他可滚动容器）。 */
export function scrollPageToTop() {
  requestAnimationFrame(() => {
    try {
      const main = document.querySelector('main')
      if (main) main.scrollTo({ top: 0, behavior: 'auto' })
      const scroller = document.querySelector('[data-page-scroll="1"]')
      if (scroller) scroller.scrollTo({ top: 0, behavior: 'auto' })
      window.scrollTo({ top: 0, behavior: 'auto' })
      document.documentElement.scrollTop = 0
      document.body.scrollTop = 0
    } catch { /* ignore */ }
  })
}
