import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from './api'

export type Loadable<T> =
  | { state: 'loading' }
  | { state: 'error'; message: string; refreshing: boolean }
  | { state: 'ready'; data: T; refreshing: boolean }

type Settled<T> = { key: string; result: { ok: true; data: T } | { ok: false; message: string } }

/**
 * Loads data whenever `deps` change; `reload()` re-runs the request. Previous results stay visible while a
 * new request is in flight (`refreshing`), and responses from superseded requests are ignored.
 */
export function useLoad<T>(load: () => Promise<T>, deps: readonly unknown[]): [Loadable<T>, () => void] {
  const [nonce, setNonce] = useState(0)
  const [settled, setSettled] = useState<Settled<T> | null>(null)
  const key = JSON.stringify([...deps, nonce])
  const latestKey = useRef(key)
  const loadRef = useRef(load)

  useEffect(() => {
    loadRef.current = load
  })

  useEffect(() => {
    latestKey.current = key
    loadRef.current().then(
      (data) => latestKey.current === key && setSettled({ key, result: { ok: true, data } }),
      (error: unknown) => latestKey.current === key && setSettled({ key, result: { ok: false, message: messageOf(error) } }),
    )
  }, [key])

  const reload = useCallback(() => setNonce((n) => n + 1), [])

  if (settled === null) return [{ state: 'loading' }, reload]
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
