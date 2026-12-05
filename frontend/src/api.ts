// Minimal API client. Same-origin requests only; the auth cookie is HttpOnly and never touched by script.
// State-changing requests carry the antiforgery token header. Requests are never retried automatically.
// The client never sends timestamps: attendance times are produced by the server from the external time API.

export type Role = 'CompanyAdmin' | 'Employee'

export interface Profile {
  employeeId: string
  companyId: string
  companyName: string
  firstName: string
  lastName: string
  email: string
  role: Role
}

export interface Shift {
  id: string
  employeeId: string
  employeeName: string | null
  clockInUtc: string
  /** Europe/Zurich local time with offset, e.g. 2026-12-05T08:10:22.46+01:00 (formatted by the server). */
  clockInZurich: string
  clockOutUtc: string | null
  clockOutZurich: string | null
  durationSeconds: number | null
  timeSource: string
}

export interface CurrentAttendance {
  status: 'ClockedIn' | 'ClockedOut'
  openShift: Shift | null
}

export type AttendanceAction = 'ClockIn' | 'ClockOut'

/** A committed attendance request, returned by the read-only reconciliation lookup. */
export interface AttendanceRequest {
  operation: AttendanceAction
  shift: Shift
}

export interface Page<T> {
  items: T[]
  page: number
  pageSize: number
  totalCount: number
}

export interface Employee {
  id: string
  firstName: string
  lastName: string
  email: string
  role: Role
  isActive: boolean
  isClockedIn: boolean
  createdAtUtc: string
  deactivatedAtUtc: string | null
}

/** Server-side totals for shifts whose clock-in falls in the Zurich date range (D16). */
export interface EmployeeSummary {
  employeeId: string
  employeeName: string
  isActive: boolean
  closedShifts: number
  openShifts: number
  /** Exact UTC duration of closed shifts, rounded down to whole seconds once by the server. */
  workedSeconds: number
}

export interface AttendanceSummary {
  from: string
  to: string
  employees: EmployeeSummary[]
  totals: { employees: number; closedShifts: number; openShifts: number; workedSeconds: number }
}

export interface NewEmployee {
  firstName: string
  lastName: string
  email: string
  initialPassword: string
}

export interface HistoryFilter {
  from?: string
  to?: string
  page: number
  pageSize: number
  employeeId?: string
}

export class ApiError extends Error {
  readonly status: number
  readonly code?: string

  constructor(status: number, message: string, code?: string) {
    super(message)
    this.status = status
    this.code = code
  }

  /**
   * True when the outcome of a mutation is unknown: no response (network failure), an unexpected server error
   * without a stable error code, or a success status whose body could not be read (the change may have committed).
   */
  get isUncertain(): boolean {
    return this.status === 0 || this.code === UNREADABLE_RESPONSE || (this.status >= 500 && !this.code)
  }
}

const UNREADABLE_RESPONSE = 'response.unreadable'

let antiforgeryToken: string | null = null
let onUnauthorized: (() => void) | null = null

/** Called when an authenticated request returns 401 (session expired, signed out elsewhere, or deactivated). */
export function setUnauthorizedHandler(handler: (() => void) | null): void {
  onUnauthorized = handler
}

async function refreshAntiforgeryToken(): Promise<void> {
  let response: Response
  try {
    response = await fetch('/api/auth/antiforgery', { credentials: 'same-origin', cache: 'no-store' })
  } catch {
    throw new ApiError(0, 'The server could not be reached. Check your connection and try again.')
  }
  if (!response.ok) {
    throw new ApiError(response.status, 'Could not obtain a security token. Please reload the page.')
  }
  antiforgeryToken = ((await response.json()) as { requestToken: string }).requestToken
}

async function request<T>(
  path: string,
  method: 'GET' | 'POST' = 'GET',
  body?: unknown,
  notifyUnauthorized = true,
  extraHeaders: Record<string, string> = {},
): Promise<T> {
  const isMutation = method !== 'GET'
  if (isMutation && antiforgeryToken === null) {
    await refreshAntiforgeryToken()
  }

  const headers: Record<string, string> = { Accept: 'application/json', ...extraHeaders }
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  if (isMutation && antiforgeryToken) headers['X-XSRF-TOKEN'] = antiforgeryToken

  let response: Response
  try {
    response = await fetch(path, {
      method,
      credentials: 'same-origin',
      cache: 'no-store',
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
    })
  } catch {
    throw new ApiError(0, 'The server could not be reached. The result of the action is unknown; the page has been refreshed.')
  }

  if (!response.ok) {
    let detail = response.statusText || 'The request failed.'
    let code: string | undefined
    try {
      const problem = (await response.json()) as { detail?: string; title?: string; code?: string }
      detail = problem.detail ?? problem.title ?? detail
      code = problem.code
    } catch {
      // Non-JSON error body; keep the status text.
    }

    if (code === 'security.antiforgery_invalid') {
      // Obtain a fresh token so the user's next attempt succeeds; the failed request is not repeated automatically.
      antiforgeryToken = null
      await refreshAntiforgeryToken().catch(() => undefined)
      detail = 'Your security token expired. Please try the action again.'
    }

    if (response.status === 401 && notifyUnauthorized) {
      onUnauthorized?.()
    }

    throw new ApiError(response.status, detail, code)
  }

  if (response.status === 204) return undefined as T
  try {
    return (await response.json()) as T
  } catch {
    // The server answered with success, but the body was cut off or malformed: the change may have committed.
    throw new ApiError(response.status, 'The response could not be read, so the result of the action is unknown.', UNREADABLE_RESPONSE)
  }
}

function query(params: Record<string, string | number | boolean | undefined>): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== '') search.set(key, String(value))
  }
  const text = search.toString()
  return text ? `?${text}` : ''
}

// --- Authentication ---

export async function login(email: string, password: string): Promise<Profile> {
  // Fresh anonymous token for the login request, then a new token bound to the authenticated identity.
  await refreshAntiforgeryToken()
  const profile = await request<Profile>('/api/auth/login', 'POST', { email, password }, false)
  try {
    await refreshAntiforgeryToken()
  } catch {
    // The sign-in itself succeeded (the cookie is set). Drop the pre-login token; the next mutation fetches a new one.
    antiforgeryToken = null
  }
  return profile
}

/** Throws if the server did not confirm the sign-out; callers must then verify the session (see App). */
export async function logout(): Promise<void> {
  try {
    await request<void>('/api/auth/logout', 'POST', undefined, false)
  } finally {
    // Tokens are bound to the identity: never reuse the old one, whatever the outcome.
    antiforgeryToken = null
    await refreshAntiforgeryToken().catch(() => undefined)
  }
}

export function getProfile(): Promise<Profile> {
  return request<Profile>('/api/auth/me', 'GET', undefined, false)
}

// --- Attendance (employee) ---

export const getCurrentAttendance = () => request<CurrentAttendance>('/api/attendance/me/current')

/**
 * No body: the server obtains the timestamp from the external Europe/Zurich time API. `requestKey` identifies one
 * logical user action; resending the same key never records a second attendance event (the server replays it).
 */
export const clockIn = (requestKey: string) =>
  request<Shift>('/api/attendance/me/clock-in', 'POST', undefined, true, { 'Idempotency-Key': requestKey })

export const clockOut = (shiftId: string, requestKey: string) =>
  request<Shift>(`/api/attendance/me/shifts/${encodeURIComponent(shiftId)}/clock-out`, 'POST', undefined, true, {
    'Idempotency-Key': requestKey,
  })

/** Read-only: the committed request for this key. A 404 only means none is visible yet; it may still be in flight. */
export const getAttendanceRequest = (requestKey: string) =>
  request<AttendanceRequest>(`/api/attendance/me/requests/${encodeURIComponent(requestKey)}`)

export const getMyShifts = (filter: HistoryFilter) =>
  request<Page<Shift>>(`/api/attendance/me/shifts${query({ from: filter.from, to: filter.to, page: filter.page, pageSize: filter.pageSize })}`)

// --- Administration ---

export const getCompanyShifts = (filter: HistoryFilter) =>
  request<Page<Shift>>(`/api/attendance/shifts${query({ ...filter })}`)

export const getAttendanceSummary = (filter: { from: string; to: string; employeeId?: string }) =>
  request<AttendanceSummary>(`/api/attendance/summary${query({ ...filter })}`)

export const getEmployees = (page: number, pageSize: number, includeInactive = true) =>
  request<Page<Employee>>(`/api/employees${query({ page, pageSize, includeInactive })}`)

export const createEmployee = (employee: NewEmployee) => request<Employee>('/api/employees', 'POST', employee)

export const deactivateEmployee = (id: string) =>
  request<Employee>(`/api/employees/${encodeURIComponent(id)}/deactivate`, 'POST')
