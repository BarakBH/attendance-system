// Identity of an attendance operation whose outcome is not yet known (DECISIONS D1, D11).
//
// One user action = one Idempotency-Key. The key is stored in sessionStorage BEFORE the request is sent, so that a
// reload or a lost response does not discard it. It is cleared once the outcome is known (success or a definite
// failure). An unresolved operation is only ever resent by an explicit "retry" action of the user; it is never
// retried automatically, and a normal button press always starts a new operation with a new key.
//
// Stored: account scope, action, target shift and key. Never passwords, tokens or timestamps.

import type { AttendanceAction, Profile } from './api'

export interface PendingOperation {
  v: 1
  companyId: string
  employeeId: string
  action: AttendanceAction
  /** Target shift for Clock Out; null for Clock In. */
  shiftId: string | null
  key: string
}

const STORAGE_KEY = 'attendance.pendingOperation'

function storage(): Storage | null {
  try {
    return window.sessionStorage
  } catch {
    return null // storage disabled: the operation identity then lives only for this page
  }
}

export function newOperation(profile: Profile, action: AttendanceAction, shiftId: string | null): PendingOperation {
  return { v: 1, companyId: profile.companyId, employeeId: profile.employeeId, action, shiftId, key: crypto.randomUUID() }
}

/** The unresolved operation of this account, if any. Operations of another account are removed, never reused. */
export function loadPendingOperation(profile: Profile): PendingOperation | null {
  const store = storage()
  const raw = store?.getItem(STORAGE_KEY)
  if (!raw) return null
  try {
    const value = JSON.parse(raw) as Partial<PendingOperation>
    const valid =
      value.v === 1 &&
      (value.action === 'ClockIn' || value.action === 'ClockOut') &&
      typeof value.key === 'string' &&
      (value.action === 'ClockIn' ? value.shiftId === null : typeof value.shiftId === 'string')
    if (valid && value.companyId === profile.companyId && value.employeeId === profile.employeeId) {
      return value as PendingOperation
    }
  } catch {
    // Corrupt entry: discard below.
  }
  store?.removeItem(STORAGE_KEY)
  return null
}

export function savePendingOperation(operation: PendingOperation): void {
  storage()?.setItem(STORAGE_KEY, JSON.stringify(operation))
}

export function clearPendingOperation(): void {
  storage()?.removeItem(STORAGE_KEY)
}
