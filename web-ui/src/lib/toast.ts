export interface GlobalToastMessage {
  id: number
  text: string
  ok: boolean
}

type Listener = (msg: GlobalToastMessage) => void
const listeners = new Set<Listener>()
let seq = 0

export function showGlobalToast(text: string, ok = true) {
  if (!text) return
  const msg: GlobalToastMessage = { id: ++seq, text, ok }
  listeners.forEach((l) => l(msg))
}

export function subscribeGlobalToast(fn: Listener): () => void {
  listeners.add(fn)
  return () => { listeners.delete(fn) }
}
