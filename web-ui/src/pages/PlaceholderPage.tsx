export function PlaceholderPage({ title, description }: { title: string; description: string }) {
  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold">{title}</h1>
      <p className="mt-1 text-sm text-[var(--text-muted)]">{description}</p>
      <div className="mt-6 rounded-xl border border-dashed border-[var(--border)] p-10 text-center text-sm text-[var(--text-muted)]">
        该页面将在后续阶段实现
      </div>
    </div>
  )
}
