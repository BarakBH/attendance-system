import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from './api'

export type Loadable<T> =
  | { state: 'loading' }
  | { state: 'error'; message: string; refreshing: boolean }
  | { state: 'ready'; data: T; refreshing: boolean }

type Settled<T> = { key: string; depsKey: string; result: { ok: true; data: T } | { ok: false; message: string } }

/**
 * Loads data whenever `deps` change; `reload()` re-runs the request. When `deps` change (for example a new date
 * range, employee filter or page), the state is `loading` until the new response arrives, so results for the
 * previous inputs are never shown as current. A `reload()` with unchanged inputs keeps the current data visible
 * (`refreshing`). Responses from superseded requests are ignored.
 */
export function useLoad<T>(load: () => Promise<T>, deps: readonly unknown[]): [Loadable<T>, () => void] {
  const [nonce, setNonce] = useState(0)
  const [settled, setSettled] = useState<Settled<T> | null>(null)
  const depsKey = JSON.stringify(deps)
  const key = JSON.stringify([...deps, nonce])
  const latestKey = useRef(key)
  const loadRef = useRef(load)

  useEffect(() => {
    loadRef.current = load
  })

  useEffect(() => {
    latestKey.current = key
    loadRef.current().then(
      (data) => latestKey.current === key && setSettled({ key, depsKey, result: { ok: true, data } }),
      (error: unknown) => latestKey.current === key && setSettled({ key, depsKey, result: { ok: false, message: messageOf(error) } }),
    )
  }, [key, depsKey]) // key already contains depsKey; listed for the linter

  const reload = useCallback(() => setNonce((n) => n + 1), [])

  // No result yet, or only a result for different inputs: never present it as current.
  if (settled === null || settled.depsKey !== depsKey) return [{ state: 'loading' }, reload]
  const refreshing = settled.key !== key
  return [
    settled.result.ok
      ? { state: 'ready', data: settled.result.data, refreshing }
      : { state: 'error', message: settled.result.message, refreshing },
    reload,
  ]
}

export function messageOf(error: unknown): string {
  return error instanceof ApiError ? error.message : 'Something went wrong. Please try again.'
}
