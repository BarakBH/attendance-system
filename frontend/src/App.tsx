import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { ApiError, getProfile, login, logout, setUnauthorizedHandler, type Profile } from './api'
import { Alert, Spinner } from './components'
import { fullName } from './format'
import { clearPendingOperation } from './pendingOperation'
import { AttendancePage } from './pages/AttendancePage'
import { CompanyAttendancePage } from './pages/CompanyAttendancePage'
import { EmployeesPage } from './pages/EmployeesPage'

type Session =
  | { status: 'loading' }
  | { status: 'anonymous'; reason?: string }
  | { status: 'authenticated'; profile: Profile }

type View = 'attendance' | 'employees' | 'company-attendance'

const adminViews: View[] = ['employees', 'company-attendance']

function viewFromHash(): View {
  const value = window.location.hash.replace(/^#\/?/, '')
  return value === 'employees' || value === 'company-attendance' ? value : 'attendance'
}

export default function App() {
  const [session, setSession] = useState<Session>({ status: 'loading' })

  useEffect(() => {
    getProfile()
      .then((profile) => setSession({ status: 'authenticated', profile }))
      .catch(() => setSession({ status: 'anonymous' }))
  }, [])

  // Any 401 from an authenticated call (expired session, deactivation, sign-out elsewhere) returns to sign-in.
  useEffect(() => {
    setUnauthorizedHandler(() => setSession({ status: 'anonymous', reason: 'Your session has ended. Please sign in again.' }))
    return () => setUnauthorizedHandler(null)
  }, [])

  if (session.status === 'loading') {
    return (
      <main className="page narrow">
        <Spinner />
      </main>
    )
  }

  if (session.status === 'anonymous') {
    return <LoginPage reason={session.reason} onLoggedIn={(profile) => setSession({ status: 'authenticated', profile })} />
  }

  return <Shell profile={session.profile} onSignedOut={() => setSession({ status: 'anonymous' })} />
}

function Shell({ profile, onSignedOut }: { profile: Profile; onSignedOut: () => void }) {
  const isAdmin = profile.role === 'CompanyAdmin'
  const [view, setView] = useState<View>(viewFromHash)
  const [signingOut, setSigningOut] = useState(false)

  useEffect(() => {
    const onHash = () => setView(viewFromHash())
    window.addEventListener('hashchange', onHash)
    return () => window.removeEventListener('hashchange', onHash)
  }, [])

  const effectiveView: View = !isAdmin && adminViews.includes(view) ? 'attendance' : view

  // Set when the server did not confirm the sign-out: the session may still be active on this device.
  const [unconfirmed, setUnconfirmed] = useState<'still-active' | 'unreachable' | null>(null)

  const signOut = useCallback(async () => {
    setSigningOut(true)
    let signedOut = false
    try {
      await logout()
      signedOut = true
    } catch {
      // The outcome is unknown (the cookie deletion may or may not have reached this browser): ask the server.
      try {
        await getProfile()
        setUnconfirmed('still-active')
      } catch (error) {
        if (error instanceof ApiError && error.status === 401) signedOut = true
        else setUnconfirmed('unreachable')
      }
    } finally {
      setSigningOut(false)
    }

    if (signedOut) {
      clearPendingOperation()
      window.location.hash = ''
      onSignedOut()
    }
  }, [onSignedOut])

  const navItems: { view: View; label: string }[] = [
    { view: 'attendance', label: 'My attendance' },
    ...(isAdmin
      ? ([
          { view: 'employees', label: 'Employees' },
          { view: 'company-attendance', label: 'Company attendance' },
        ] as const)
      : []),
  ]

  return (
    <>
      <header className="appbar">
        <div className="appbar-inner">
          <div className="brand">
            <span className="logo" aria-hidden="true">
              ◷
            </span>
            <div>
              <strong>{profile.companyName}</strong>
              <span className="muted brand-sub">Attendance</span>
            </div>
          </div>
          <nav className="tabs" aria-label="Main">
            {navItems.map((item) => (
              <a key={item.view} href={`#/${item.view}`} className={effectiveView === item.view ? 'active' : undefined} aria-current={effectiveView === item.view ? 'page' : undefined}>
                {item.label}
              </a>
            ))}
          </nav>
          <div className="user">
            <div className="user-text">
              <span>{fullName(profile)}</span>
              <span className="muted">{isAdmin ? 'Administrator' : 'Employee'}</span>
            </div>
            <button type="button" className="secondary small" disabled={signingOut} onClick={signOut}>
              {signingOut ? 'Signing out…' : 'Sign out'}
            </button>
          </div>
        </div>
      </header>
      <main className="page">
        {unconfirmed ? (
          <section className="card session-panel" role="alertdialog" aria-labelledby="session-panel-title">
            <h2 id="session-panel-title">Sign-out could not be confirmed</h2>
            <p>
              {unconfirmed === 'still-active'
                ? 'Your session is still active on this device. Anyone using this browser can continue as you.'
                : 'The server could not be reached, so your session may still be active on this device.'}
            </p>
            <div className="status-actions">
              <button type="button" disabled={signingOut} onClick={signOut}>
                {signingOut ? 'Signing out…' : 'Try sign-out again'}
              </button>
              <button type="button" className="secondary" disabled={signingOut} onClick={() => setUnconfirmed(null)}>
                Continue working
              </button>
            </div>
          </section>
        ) : (
          <>
            {effectiveView === 'attendance' && <AttendancePage profile={profile} />}
            {effectiveView === 'employees' && <EmployeesPage currentEmployeeId={profile.employeeId} />}
            {effectiveView === 'company-attendance' && <CompanyAttendancePage />}
          </>
        )}
      </main>
      <footer className="footer muted">All times are shown in Europe/Zurich with their UTC offset.</footer>
    </>
  )
}

function LoginPage({ onLoggedIn, reason }: { onLoggedIn: (profile: Profile) => void; reason?: string }) {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function handleSubmit(event: FormEvent) {
    event.preventDefault()
    setPending(true)
    setError(null)
    try {
      onLoggedIn(await login(email, password))
    } catch (e) {
      if (e instanceof ApiError && e.status === 429) setError('Too many sign-in attempts. Please wait a minute and try again.')
      else setError(e instanceof ApiError ? e.message : 'Sign-in failed.')
    } finally {
      setPending(false)
    }
  }

  return (
    <main className="page narrow">
      <form className="card login" onSubmit={handleSubmit}>
        <div className="brand">
          <span className="logo" aria-hidden="true">
            ◷
          </span>
          <h1>Attendance</h1>
        </div>
        <p className="muted">Sign in with your company account.</p>
        {reason && !error && <Alert kind="info">{reason}</Alert>}
        <label>
          Email
          <input type="email" autoComplete="username" required value={email} onChange={(e) => setEmail(e.target.value)} />
        </label>
        <label>
          Password
          <input type="password" autoComplete="current-password" required value={password} onChange={(e) => setPassword(e.target.value)} />
        </label>
        {error && <Alert kind="error">{error}</Alert>}
        <button type="submit" disabled={pending}>
          {pending ? 'Signing in…' : 'Sign in'}
        </button>
      </form>
    </main>
  )
}
