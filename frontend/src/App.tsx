import { useEffect, useState, type FormEvent } from 'react'
import { ApiError, getProfile, login, logout, type Profile } from './api'

type Session = { status: 'loading' } | { status: 'anonymous' } | { status: 'authenticated'; profile: Profile }

export default function App() {
  const [session, setSession] = useState<Session>({ status: 'loading' })

  useEffect(() => {
    getProfile()
      .then((profile) => setSession({ status: 'authenticated', profile }))
      .catch(() => setSession({ status: 'anonymous' }))
  }, [])

  if (session.status === 'loading') {
    return <main className="page"><p className="muted">Loading…</p></main>
  }

  if (session.status === 'anonymous') {
    return <LoginPage onLoggedIn={(profile) => setSession({ status: 'authenticated', profile })} />
  }

  return (
    <main className="page">
      <header className="topbar">
        <div>
          <strong>{session.profile.companyName}</strong>
          <span className="muted"> · {session.profile.firstName} {session.profile.lastName} ({session.profile.role === 'CompanyAdmin' ? 'Administrator' : 'Employee'})</span>
        </div>
        <button
          type="button"
          className="secondary"
          onClick={async () => {
            await logout().catch(() => undefined)
            setSession({ status: 'anonymous' })
          }}
        >
          Sign out
        </button>
      </header>
      <section className="card">
        <h2>Signed in</h2>
        <p className="muted">Attendance features are added in the next milestone.</p>
      </section>
    </main>
  )
}

function LoginPage({ onLoggedIn }: { onLoggedIn: (profile: Profile) => void }) {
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
      setError(e instanceof ApiError ? e.message : 'Sign-in failed.')
    } finally {
      setPending(false)
    }
  }

  return (
    <main className="page narrow">
      <form className="card" onSubmit={handleSubmit}>
        <h1>Attendance</h1>
        <label>
          Email
          <input type="email" autoComplete="username" required value={email} onChange={(e) => setEmail(e.target.value)} />
        </label>
        <label>
          Password
          <input type="password" autoComplete="current-password" required value={password} onChange={(e) => setPassword(e.target.value)} />
        </label>
        {error && <p className="error" role="alert">{error}</p>}
        <button type="submit" disabled={pending}>{pending ? 'Signing in…' : 'Sign in'}</button>
      </form>
    </main>
  )
}
