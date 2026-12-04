import { useState, type ReactNode } from 'react'
import type { Page, Shift } from './api'
import { dayDifference, formatDuration, zurichParts } from './format'

// --- Feedback ---

export function Alert({ kind, children, onDismiss }: { kind: 'error' | 'success' | 'info'; children: ReactNode; onDismiss?: () => void }) {
  return (
    <div className={`alert alert-${kind}`} role={kind === 'error' ? 'alert' : 'status'}>
      <span>{children}</span>
      {onDismiss && (
        <button type="button" className="link" onClick={onDismiss} aria-label="Dismiss">
          ✕
        </button>
      )}
    </div>
  )
}

export function Spinner({ label = 'Loading…' }: { label?: string }) {
  return (
    <p className="muted loading" role="status">
      <span className="spinner" aria-hidden="true" /> {label}
    </p>
  )
}

export function Badge({ tone, children }: { tone: 'green' | 'gray' | 'blue' | 'amber'; children: ReactNode }) {
  return <span className={`badge badge-${tone}`}>{children}</span>
}

// --- Time display ---

/** Zurich-local date and time with offset, exactly as provided by the server. */
export function ZurichTime({ value, showDate = true }: { value: string; showDate?: boolean }) {
  const parts = zurichParts(value)
  if (!parts) return <span>{value}</span>
  return (
    <span className="zoned">
      {showDate && <span>{parts.date}</span>} <strong>{parts.time}</strong> <span className="offset">{parts.offset}</span>
    </span>
  )
}

// --- Filters and pagination ---

export interface DateRange {
  from: string
  to: string
}

/** Zurich calendar dates (yyyy-MM-dd), applied by the server to the clock-in instant. */
export function DateRangeFilter({ value, onChange, children }: { value: DateRange; onChange: (range: DateRange) => void; children?: ReactNode }) {
  const [draft, setDraft] = useState(value)
  const invalid = draft.from !== '' && draft.to !== '' && draft.to < draft.from

  return (
    <form
      className="filters"
      onSubmit={(event) => {
        event.preventDefault()
        if (!invalid) onChange(draft)
      }}
    >
      {children}
      <label>
        From (clock-in date)
        <input type="date" value={draft.from} max={draft.to || undefined} onChange={(e) => setDraft({ ...draft, from: e.target.value })} />
      </label>
      <label>
        To
        <input type="date" value={draft.to} min={draft.from || undefined} onChange={(e) => setDraft({ ...draft, to: e.target.value })} />
      </label>
      <div className="filter-actions">
        <button type="submit" disabled={invalid}>
          Apply
        </button>
        <button
          type="button"
          className="secondary"
          disabled={!value.from && !value.to && !draft.from && !draft.to}
          onClick={() => {
            setDraft({ from: '', to: '' })
            onChange({ from: '', to: '' })
          }}
        >
          Clear
        </button>
      </div>
      {invalid && <p className="field-error">“To” must be on or after “From”.</p>}
    </form>
  )
}

export function Pagination({ page, onPage }: { page: Page<unknown>; onPage: (page: number) => void }) {
  const pages = Math.max(1, Math.ceil(page.totalCount / page.pageSize))
  if (page.totalCount === 0) return null
  const first = (page.page - 1) * page.pageSize + 1
  const last = Math.min(page.page * page.pageSize, page.totalCount)
  return (
    <nav className="pagination" aria-label="Pagination">
      <span className="muted">
        {first}–{last} of {page.totalCount}
      </span>
      <div>
        <button type="button" className="secondary small" disabled={page.page <= 1} onClick={() => onPage(page.page - 1)}>
          ← Previous
        </button>
        <span className="muted page-number">
          Page {page.page} of {pages}
        </span>
        <button type="button" className="secondary small" disabled={page.page >= pages} onClick={() => onPage(page.page + 1)}>
          Next →
        </button>
      </div>
    </nav>
  )
}

// --- Shift table ---

export function ShiftTable({ shifts, showEmployee, emptyText }: { shifts: Shift[]; showEmployee: boolean; emptyText: string }) {
  if (shifts.length === 0) {
    return <p className="empty">{emptyText}</p>
  }

  return (
    <div className="table-wrap">
      <table>
        <thead>
          <tr>
            {showEmployee && <th>Employee</th>}
            <th>Clock in (Zurich)</th>
            <th>Clock out (Zurich)</th>
            <th>Duration</th>
            <th>Status</th>
          </tr>
        </thead>
        <tbody>
          {shifts.map((shift) => {
            const days = dayDifference(shift.clockInZurich, shift.clockOutZurich)
            return (
              <tr key={shift.id}>
                {showEmployee && <td data-label="Employee">{shift.employeeName}</td>}
                <td data-label="Clock in">
                  <ZurichTime value={shift.clockInZurich} />
                </td>
                <td data-label="Clock out">
                  {shift.clockOutZurich ? (
                    <>
                      <ZurichTime value={shift.clockOutZurich} />
                      {days > 0 && (
                        <span className="overnight" title="Shift ends on a later calendar day">
                          {' '}+{days} day{days > 1 ? 's' : ''}
                        </span>
                      )}
                    </>
                  ) : (
                    <span className="muted">—</span>
                  )}
                </td>
                <td data-label="Duration">{formatDuration(shift.durationSeconds)}</td>
                <td data-label="Status">{shift.clockOutUtc ? <Badge tone="gray">Closed</Badge> : <Badge tone="green">Open</Badge>}</td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}
