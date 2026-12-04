import { useState, type FormEvent } from 'react'
import { ApiError, createEmployee, deactivateEmployee, getEmployees, type Employee, type NewEmployee } from '../api'
import { Alert, Badge, Pagination, Spinner } from '../components'
import { messageOf, useLoad } from '../hooks'
import { fullName } from '../format'

const PAGE_SIZE = 10

export function EmployeesPage({ currentEmployeeId }: { currentEmployeeId: string }) {
  const [page, setPage] = useState(1)
  const [includeInactive, setIncludeInactive] = useState(true)
  const [showCreate, setShowCreate] = useState(false)
  const [notice, setNotice] = useState<{ kind: 'success' | 'error'; text: string } | null>(null)
  const [employees, reload] = useLoad(() => getEmployees(page, PAGE_SIZE, includeInactive), [page, includeInactive])

  return (
    <div className="stack">
      <section className="card">
        <div className="section-head">
          <h2>Employees</h2>
          <div className="head-actions">
            <label className="checkbox">
              <input
                type="checkbox"
                checked={includeInactive}
                onChange={(e) => {
                  setIncludeInactive(e.target.checked)
                  setPage(1)
                }}
              />
              Show inactive
            </label>
            {!showCreate && (
              <button type="button" onClick={() => setShowCreate(true)}>
                + New employee
              </button>
            )}
          </div>
        </div>

        {showCreate && (
          <CreateEmployeeForm
            onCancel={() => setShowCreate(false)}
            onCreated={(employee) => {
              setShowCreate(false)
              setNotice({ kind: 'success', text: `${fullName(employee)} was created and can now sign in with the initial password.` })
              reload()
            }}
          />
        )}

        {notice && (
          <Alert kind={notice.kind} onDismiss={() => setNotice(null)}>
            {notice.text}
          </Alert>
        )}

        {employees.state === 'loading' && <Spinner label="Loading employees…" />}
        {employees.state === 'error' && <Alert kind="error">{employees.message}</Alert>}
        {employees.state === 'ready' &&
          (employees.data.items.length === 0 ? (
            <p className="empty">No employees found.</p>
          ) : (
            <>
              <div className="table-wrap">
                <table>
                  <thead>
                    <tr>
                      <th>Name</th>
                      <th>Email</th>
                      <th>Role</th>
                      <th>Status</th>
                      <th aria-label="Actions" />
                    </tr>
                  </thead>
                  <tbody>
                    {employees.data.items.map((employee) => (
                      <EmployeeRow
                        key={employee.id}
                        employee={employee}
                        isSelf={employee.id === currentEmployeeId}
                        onDeactivated={() => {
                          setNotice({ kind: 'success', text: `${fullName(employee)} was deactivated. Their attendance history is kept.` })
                          reload()
                        }}
                        onConflict={(text) => {
                          setNotice({ kind: 'error', text })
                          reload()
                        }}
                      />
                    ))}
                  </tbody>
                </table>
              </div>
              <Pagination page={employees.data} onPage={setPage} />
            </>
          ))}
      </section>
    </div>
  )
}

function EmployeeRow({
  employee,
  isSelf,
  onDeactivated,
  onConflict,
}: {
  employee: Employee
  isSelf: boolean
  onDeactivated: () => void
  onConflict: (message: string) => void
}) {
  const [confirming, setConfirming] = useState(false)
  const [pending, setPending] = useState(false)

  async function deactivate() {
    setPending(true)
    try {
      await deactivateEmployee(employee.id)
      onDeactivated()
    } catch (error) {
      onConflict(describeDeactivationFailure(error, employee))
    } finally {
      setPending(false)
      setConfirming(false)
    }
  }

  return (
    <tr className={employee.isActive ? undefined : 'inactive-row'}>
      <td data-label="Name">
        {fullName(employee)} {isSelf && <span className="muted">(you)</span>}
      </td>
      <td data-label="Email" className="break">
        {employee.email}
      </td>
      <td data-label="Role">{employee.role === 'CompanyAdmin' ? <Badge tone="blue">Administrator</Badge> : 'Employee'}</td>
      <td data-label="Status">
        {employee.isActive ? <Badge tone="green">Active</Badge> : <Badge tone="gray">Inactive</Badge>}{' '}
        {employee.isClockedIn && <Badge tone="amber">Clocked in</Badge>}
      </td>
      <td className="actions">
        {employee.isActive && !isSelf && !confirming && (
          <button type="button" className="secondary small danger-outline" onClick={() => setConfirming(true)}>
            Deactivate
          </button>
        )}
        {confirming && (
          <div className="confirm" role="group" aria-label={`Confirm deactivation of ${fullName(employee)}`}>
            <span>Deactivate {employee.firstName}? They will be signed out and unable to sign in.</span>
            <div>
              <button type="button" className="small danger" disabled={pending} onClick={deactivate}>
                {pending ? 'Deactivating…' : 'Yes, deactivate'}
              </button>
              <button type="button" className="secondary small" disabled={pending} onClick={() => setConfirming(false)}>
                Cancel
              </button>
            </div>
          </div>
        )}
      </td>
    </tr>
  )
}

function describeDeactivationFailure(error: unknown, employee: Employee): string {
  if (error instanceof ApiError) {
    switch (error.code) {
      case 'employee.has_open_shift':
        return `${fullName(employee)} is currently clocked in. They must clock out before they can be deactivated.`
      case 'employee.cannot_deactivate_self':
        return 'You cannot deactivate your own account.'
      case 'employee.not_found':
        return 'This employee no longer exists in your company. The list has been refreshed.'
    }
  }
  return messageOf(error)
}

const emptyForm: NewEmployee = { firstName: '', lastName: '', email: '', initialPassword: '' }

/** Creates a regular employee. There is deliberately no role field: administrators are provisioned separately. */
function CreateEmployeeForm({ onCreated, onCancel }: { onCreated: (employee: Employee) => void; onCancel: () => void }) {
  const [form, setForm] = useState<NewEmployee>(emptyForm)
  const [errors, setErrors] = useState<Partial<Record<keyof NewEmployee, string>>>({})
  const [serverError, setServerError] = useState<string | null>(null)
  const [pending, setPending] = useState(false)

  function validate(): boolean {
    const next: Partial<Record<keyof NewEmployee, string>> = {}
    if (!form.firstName.trim()) next.firstName = 'First name is required.'
    if (!form.lastName.trim()) next.lastName = 'Last name is required.'
    if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(form.email.trim())) next.email = 'Enter a valid email address.'
    const p = form.initialPassword
    if (p.length < 10 || !/[a-z]/.test(p) || !/[A-Z]/.test(p) || !/\d/.test(p)) {
      next.initialPassword = 'At least 10 characters, with upper- and lower-case letters and a digit.'
    }
    setErrors(next)
    return Object.keys(next).length === 0
  }

  async function submit(event: FormEvent) {
    event.preventDefault()
    setServerError(null)
    if (!validate()) return
    setPending(true)
    try {
      onCreated(await createEmployee({ ...form, firstName: form.firstName.trim(), lastName: form.lastName.trim(), email: form.email.trim() }))
    } catch (error) {
      if (error instanceof ApiError && error.code === 'employee.email_taken') {
        setErrors({ email: 'An account with this email address already exists.' })
      } else {
        setServerError(messageOf(error))
      }
    } finally {
      setPending(false)
    }
  }

  const field = (key: keyof NewEmployee, label: string, type = 'text', autoComplete = 'off') => (
    <label>
      {label}
      <input
        type={type}
        value={form[key]}
        autoComplete={autoComplete}
        aria-invalid={errors[key] ? true : undefined}
        onChange={(e) => setForm({ ...form, [key]: e.target.value })}
      />
      {errors[key] && <span className="field-error">{errors[key]}</span>}
    </label>
  )

  return (
    <form className="subcard" onSubmit={submit} noValidate>
      <h3>New employee</h3>
      <div className="form-grid">
        {field('firstName', 'First name')}
        {field('lastName', 'Last name')}
        {field('email', 'Email', 'email')}
        {field('initialPassword', 'Initial password', 'password', 'new-password')}
      </div>
      <p className="muted small-text">The new account has the Employee role. Share the initial password with the employee through a secure channel.</p>
      {serverError && <Alert kind="error">{serverError}</Alert>}
      <div className="form-actions">
        <button type="submit" disabled={pending}>
          {pending ? 'Creating…' : 'Create employee'}
        </button>
        <button type="button" className="secondary" disabled={pending} onClick={onCancel}>
          Cancel
        </button>
      </div>
    </form>
  )
}
