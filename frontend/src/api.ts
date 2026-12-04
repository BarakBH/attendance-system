// Minimal API client. Same-origin requests only; the auth cookie is HttpOnly and never touched by script.
// State-changing requests carry the antiforgery token header. Mutations are never retried automatically.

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

export class ApiError extends Error {
  readonly status: number
  readonly code?: string

  constructor(status: number, message: string, code?: string) {
    super(message)
    this.status = status
    this.code = code
  }
}

let antiforgeryToken: string | null = null

async function refreshAntiforgeryToken(): Promise<void> {
  const response = await fetch('/api/auth/antiforgery', { credentials: 'same-origin' })
  if (!response.ok) {
    throw new ApiError(response.status, 'Could not obtain a security token. Please reload the page.')
  }
  antiforgeryToken = ((await response.json()) as { requestToken: string }).requestToken
}

async function request<T>(path: string, method: 'GET' | 'POST' = 'GET', body?: unknown): Promise<T> {
  const isMutation = method !== 'GET'
  if (isMutation && antiforgeryToken === null) {
    await refreshAntiforgeryToken()
  }

  const headers: Record<string, string> = {}
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  if (isMutation && antiforgeryToken) headers['X-XSRF-TOKEN'] = antiforgeryToken

  let response: Response
  try {
    response = await fetch(path, {
      method,
      credentials: 'same-origin',
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
    })
  } catch {
    throw new ApiError(0, 'The server could not be reached. Check your connection and try again.')
  }

  if (!response.ok) {
    let detail = response.statusText || 'Request failed.'
    let code: string | undefined
    try {
      const problem = (await response.json()) as { detail?: string; title?: string; code?: string }
      detail = problem.detail ?? problem.title ?? detail
      code = problem.code
    } catch {
      // Non-JSON error body; keep the status text.
    }
    throw new ApiError(response.status, detail, code)
  }

  return response.status === 204 ? (undefined as T) : ((await response.json()) as T)
}

export async function login(email: string, password: string): Promise<Profile> {
  // Fresh anonymous token for the login request, then a new token bound to the authenticated identity.
  await refreshAntiforgeryToken()
  const profile = await request<Profile>('/api/auth/login', 'POST', { email, password })
  await refreshAntiforgeryToken()
  return profile
}

export async function logout(): Promise<void> {
  try {
    await request<void>('/api/auth/logout', 'POST')
  } finally {
    await refreshAntiforgeryToken()
  }
}

export function getProfile(): Promise<Profile> {
  return request<Profile>('/api/auth/me')
}
