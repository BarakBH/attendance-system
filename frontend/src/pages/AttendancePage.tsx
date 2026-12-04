import { useRef, useState } from 'react'
import { ApiError, clockIn, clockOut, getCurrentAttendance, getMyShifts } from '../api'
import { Alert, Badge, DateRangeFilter, Pagination, ShiftTable, Spinner, ZurichTime, type DateRange } from '../components'
import { messageOf, useLoad } from '../hooks'

const PAGE_SIZE = 10

type Notice = { kind: 'error' | 'success' | 'info'; text: string } | null

/**
 * Personal attendance. Clock In / Clock Out send no timestamp: the server obtains it from the external
 * Europe/Zurich time API. After any conflict or uncertain outcome the status is re-read from the server
 * instead of retrying, so the screen always reflects what was actually recorded.
 */
export function AttendancePage() {
  const [range, setRange] = useState<DateRange>({ from: '', to: '' })
  const [page, setPage] = useState(1)
  const [pending, setPending] = useState(false)
  const inFlight = useRef(false)
  const [notice, setNotice] = useState<Notice>(null)

  const [current, reloadCurrent] = useLoad(getCurrentAttendance, [])
  const [history, reloadHistory] = useLoad(() => getMyShifts({ ...range, page, pageSize: PAGE_SIZE }), [range, page])

  function refresh() {
    reloadCurrent()
    reloadHistory()
  }

  async function mutate(action: 'in' | 'out') {
    // The ref blocks a second click in the same frame, before the disabled state has rendered.
    if (current.state !== 'ready' || inFlight.current) return
    inFlight.current = true
    setPending(true)
    setNotice(null)
    try {
      if (action === 'in') {
        await clockIn()
        setNotice({ kind: 'success', text: 'Clocked in. The time was recorded from the external Zurich time service.' })
      } else {
        const shift = current.data.openShift
        if (!shift) return
        await clockOut(shift.id)
        setNotice({ kind: 'success', text: 'Clocked out. The time was recorded from the external Zurich time service.' })
      }
    } catch (error) {
      setNotice({ kind: 'error', text: describeFailure(error) })
    } finally {
      // Always reconcile with the server: covers success, conflicts (e.g. another tab) and unknown outcomes.
      inFlight.current = false
      setPending(false)
      refresh()
    }
  }

  return (
    <div className="stack">
      <section className="card status-card" aria-live="polite">
        <div className="status-head">
          <h2>Current status</h2>
          {current.state === 'ready' &&
            (current.data.status === 'ClockedIn' ? <Badge tone="green">● Clocked in</Badge> : <Badge tone="gray">Clocked out</Badge>)}
        </div>

        {current.state === 'loading' && <Spinner label="Loading status…" />}
        {current.state === 'error' && (
          <Alert kind="error">
            {current.message}{' '}
            <button type="button" className="link" onClick={reloadCurrent}>
              Retry
            </button>
          </Alert>
        )}

        {current.state === 'ready' && (
          <>
            {current.data.openShift ? (
              <p className="status-detail">
                Shift started <ZurichTime value={current.data.openShift.clockInZurich} />
              </p>
            ) : (
              <p className="status-detail muted">You are not clocked in.</p>
            )}

            <div className="status-actions">
              {current.data.status === 'ClockedIn' ? (
                <button type="button" className="big danger" disabled={pending} onClick={() => mutate('out')}>
                  {pending ? 'Recording…' : 'Clock out'}
                </button>
              ) : (
                <button type="button" className="big" disabled={pending} onClick={() => mutate('in')}>
                  {pending ? 'Recording…' : 'Clock in'}
                </button>
              )}
              <span className="muted small-text">Times come from the Europe/Zurich time service, not from this device.</span>
            </div>
          </>
        )}

        {notice && (
          <Alert kind={notice.kind} onDismiss={() => setNotice(null)}>
            {notice.text}
          </Alert>
        )}
      </section>

      <section className="card">
        <div className="section-head">
          <h2>My attendance history</h2>
        </div>
        <DateRangeFilter
          value={range}
          onChange={(next) => {
            setRange(next)
            setPage(1)
          }}
        />
        {history.state === 'loading' && <Spinner label="Loading history…" />}
        {history.state === 'error' && <Alert kind="error">{history.message}</Alert>}
        {history.state === 'ready' && (
          <>
            <ShiftTable
              shifts={history.data.items}
              showEmployee={false}
              emptyText={range.from || range.to ? 'No shifts in the selected date range.' : 'No shifts recorded yet. Clock in to start your first shift.'}
            />
            <Pagination page={history.data} onPage={setPage} />
          </>
        )}
      </section>
    </div>
  )
}

function describeFailure(error: unknown): string {
  if (!(error instanceof ApiError)) return messageOf(error)
  switch (error.code) {
    case 'time.provider_unavailable':
    case 'time.provider_invalid_response':
      return 'The external Zurich time service is temporarily unavailable, so nothing was recorded. Please try again in a few seconds.'
    case 'time.inconsistent':
      return 'The time service returned a time that conflicts with your recorded attendance, so nothing was recorded. Please try again.'
    case 'attendance.already_clocked_in':
      return 'You are already clocked in (possibly from another tab or device). The status has been refreshed.'
    case 'attendance.shift_already_closed':
    case 'attendance.shift_not_found':
      return 'This shift was already closed (possibly from another tab or device). The status has been refreshed.'
    case 'attendance.concurrent_modification':
      return 'Your attendance changed at the same moment. The status has been refreshed; please check it before trying again.'
    case 'employee.inactive':
      return 'Your account is inactive and cannot record attendance.'
  }
  if (error.isUncertain) {
    return 'The result of the action is unknown. The status below has been refreshed from the server; check it before trying again.'
  }
  return error.message
}
