import { useQuery } from '@tanstack/react-query'
import { get } from './client'

export interface OperationStatus {
  createdAt?: string
  type?: string
  status?: string
  total?: number
  current?: number
  currentInfo?: string
  error?: string
  result?: unknown
  logs?: string[]
}

/**
 * Polls GET /api/operation/{opId} until the operation reports "done" or "error".
 */
export function useOperation(opId: string | null | undefined, enabled = true) {
  return useQuery({
    queryKey: ['operation', opId],
    queryFn: () => get<OperationStatus>(`/api/operation/${opId}`),
    enabled: !!opId && enabled,
    refetchInterval: (query) => {
      const s = query.state.data?.status
      return s === 'done' || s === 'error' ? false : 1000
    },
  })
}
