// 应用内确认对话框：不依赖 window.confirm（WKWebView 默认不弹 JS confirm，会静默返回 false）
export function confirmDialog(
  message: string,
  options?: { title?: string; confirmText?: string; cancelText?: string; danger?: boolean },
): Promise<boolean> {
  return new Promise((resolve) => {
    const title = options?.title ?? '确认操作'
    const confirmText = options?.confirmText ?? '确定'
    const cancelText = options?.cancelText ?? '取消'
    const danger = options?.danger ?? true

    const overlay = document.createElement('div')
    overlay.setAttribute('role', 'dialog')
    overlay.setAttribute('aria-modal', 'true')
    overlay.style.cssText =
      'position:fixed;inset:0;z-index:9999;display:flex;align-items:center;justify-content:center;background:rgba(0,0,0,.55);padding:16px;'

    const box = document.createElement('div')
    box.style.cssText =
      'width:100%;max-width:420px;max-height:calc(100dvh - 32px);overflow-y:auto;border-radius:12px;border:1px solid var(--border,#333);background:var(--bg-card,#1e222a);color:var(--text,#e5e7eb);box-shadow:0 12px 40px rgba(0,0,0,.45);padding:18px 20px;font-size:14px;line-height:1.6;'

    const h = document.createElement('div')
    h.textContent = title
    h.style.cssText = 'font-size:15px;font-weight:600;margin-bottom:8px;'

    const p = document.createElement('div')
    p.textContent = message
    p.style.cssText = 'color:var(--text-muted,#9ca3af);white-space:pre-wrap;word-break:break-word;'

    const row = document.createElement('div')
    row.style.cssText = 'display:flex;flex-wrap:wrap;justify-content:flex-end;gap:8px;margin-top:18px;'

    const cancel = document.createElement('button')
    cancel.type = 'button'
    cancel.textContent = cancelText
    cancel.style.cssText =
      'min-height:40px;padding:8px 16px;border-radius:8px;border:1px solid var(--border,#444);background:transparent;color:var(--text,#e5e7eb);cursor:pointer;font-size:13px;'

    const ok = document.createElement('button')
    ok.type = 'button'
    ok.textContent = confirmText
    ok.style.cssText = `min-height:40px;padding:8px 16px;border-radius:8px;border:1px solid transparent;background:${
      danger ? 'var(--danger,#ef4444)' : 'var(--accent,#3b82f6)'
    };color:#fff;cursor:pointer;font-size:13px;font-weight:600;`

    let done = false
    const cleanup = (result: boolean) => {
      if (done) return
      done = true
      document.removeEventListener('keydown', onKeyDown, true)
      overlay.remove()
      resolve(result)
    }
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault()
        e.stopPropagation()
        cleanup(false)
      } else if (e.key === 'Enter') {
        e.preventDefault()
        e.stopPropagation()
        cleanup(true)
      }
    }

    cancel.onclick = (e) => {
      e.stopPropagation()
      cleanup(false)
    }
    ok.onclick = (e) => {
      e.stopPropagation()
      cleanup(true)
    }
    overlay.onclick = (e) => {
      if (e.target === overlay) cleanup(false)
    }
    box.onclick = (e) => e.stopPropagation()

    row.append(cancel, ok)
    box.append(h, p, row)
    overlay.append(box)
    document.body.append(overlay)
    document.addEventListener('keydown', onKeyDown, true)
    ok.focus()
  })
}
