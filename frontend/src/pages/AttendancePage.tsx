import { useEffect, useRef, useState } from 'react'
import { ApiError, clockIn, clockOut, getAttendanceRequest, getCurrentAttendance, getMyShifts, type AttendanceAction, type AttendanceRequest, type Profile } from '../api'
import { Alert, Badge, DateRangeFilter, Pagination, ShiftTable, Spinner, ZurichTime, type DateRange } from '../components'
import { formatZurich } from '../format'
import { messageOf, useLoad } from '../hooks'
import { clearPendingOperation, loadPendingOperation, newOperation, savePendingOperation, type PendingOperation } from '../pendingOperation'

const PAGE_SIZE = 10

type Notice = { kind: 'error' | 'success' | 'info'; text: string } | null

/** What is known about an unresolved operation: being checked, not visible on the server yet, or not checkable now. */
type PendingStatus = 'checking' | 'unconfirmed' | 'unverifiable'

const actionLabel: Record<AttendanceAction, string> = { ClockIn: 'Clock In', ClockOut: 'Clock Out' }

/**
 * Personal attendance. Clock In / Clock Out send no timestamp: the server obtains it from the external
 * Europe/Zurich time API. Each user action carries its own Idempotency-Key, persisted until its outcome is known.
 * Unknown outcomes are reconciled with a read-only lookup of that key; the request itself is only resent when the
 * user explicitly chooses "retry". Mutations are never retried automatically.
 */
export function AttendancePage({ profile }: { profile: Profile }) {
  const [range, setRange] = useState<DateRange>({ from: '', to: '' })
  const [page, setPage] = useState(1)
  const [busy, setBusy] = useState(false)
  const inFlight = useRef(false)
  const [notice, setNotice] = useState<Notice>(null)
  const [pending, setPending] = useState<PendingOperation | null>(() => loadPendingOperation(profile))
  const [pendingStatus, setPendingStatus] = useState<PendingStatus | null>(() => (pending ? 'checking' : null))
  const pendingKey = useRef(pending?.key ?? null)

  const [current, reloadCurrent] = useLoad(getCurrentAttendance, [])
  const [history, reloadHistory] = useLoad(() => getMyShifts({ ...range, page, pageSize: PAGE_SIZE }), [range, page])

  function refresh() {
    reloadCurrent()
    reloadHistory()
  }

  function track(operation: PendingOperation | null, status: PendingStatus | null) {
    pendingKey.current = operation?.key ?? null
    setPending(operation)
    setPendingStatus(status)
    if (operation) savePendingOperation(operation)
    else clearPendingOperation()
  }

  /** Read-only: did this operation commit? Never resends it. A 404 proves only that no commit is visible yet. */
  async function reconcile(operation: PendingOperation) {
    try {
      const committed = await getAttendanceRequest(operation.key)
      if (pendingKey.current !== operation.key) return
      track(null, null)
      setNotice({ kind: 'success', text: describeCommitted(committed) })
    } catch (error) {
      if (pendingKey.current !== operation.key) return
      setPendingStatus(error instanceof ApiError && error.status === 404 ? 'unconfirmed' : 'unverifiable')
      setNotice(null) // the pending banner now explains the state; drop the transient "Checking…" notice
    } finally {
      refresh()
    }
  }

  // An operation left unresolved by a reload or a lost response: check it once on arrival (read-only).
  const initial = useRef(pending)
  useEffect(() => {
    if (initial.current) void reconcile(initial.current)
    // eslint-disable-next-line react-hooks/exhaustive-deps -- run once for the operation found on mount
  }, [])

  /** `retry`: resend the unresolved operation with its original key. Otherwise this is a new action with a new key. */
  async function mutate(action: AttendanceAction, retry = false) {
    // The ref blocks a second click in the same frame, before the disabled state has rendered.
    if (current.state !== 'ready' || inFlight.current) return
    let operation: PendingOperation
    if (retry && pending?.action === action) {
      operation = pending
    } else {
      const shiftId = action === 'ClockOut' ? (current.data.openShift?.id ?? null) : null
      if (action === 'ClockOut' && !shiftId) return
      operation = newOperation(profile, action, shiftId)
    }

    track(operation, null) // persisted before sending: a reload or lost response cannot lose the key
    inFlight.current = true
    setBusy(true)
    setNotice(null)
    let uncertain = false
    try {
      const shift = operation.action === 'ClockIn' ? await clockIn(operation.key) : await clockOut(operation.shiftId!, operation.key)
      track(null, null)
      setNotice({ kind: 'success', text: describeCommitted({ operation: operation.action, shift }) })
    } catch (error) {
      uncertain = !(error instanceof ApiError) || error.isUncertain
      if (uncertain) {
        setPendingStatus('checking')
        setNotice({ kind: 'error', text: `The result of your ${actionLabel[operation.action]} is unknown. Checking with the server…` })
      } else {
        track(null, null) // definite outcome: nothing was recorded by this request
        setNotice({ kind: 'error', text: describeFailure(error) })
      }
    } finally {
      inFlight.current = false
      setBusy(false)
    }

    // Always reconcile with the server: covers success, conflicts (e.g. another tab) and unknown outcomes.
    if (uncertain) await reconcile(operation)
    else refresh()
  }

  function discardPending() {
    track(null, null)
    setNotice(null)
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
                <button type="button" className="big danger" disabled={busy} onClick={() => mutate('ClockOut')}>
                  {busy ? 'Recording…' : 'Clock out'}
                </button>
              ) : (
                <button type="button" className="big" disabled={busy} onClick={() => mutate('ClockIn')}>
                  {busy ? 'Recording…' : 'Clock in'}
                </button>
              )}
              <span className="muted small-text">Times come from the external Europe/Zurich time service, not from this device.</span>
            </div>
          </>
        )}

        {pending && pendingStatus && !busy && (
          <PendingBanner
            operation={pending}
            status={pendingStatus}
            onRetry={() => mutate(pending.action, true)}
            onCheck={() => {
              setPendingStatus('checking')
              void reconcile(pending)
            }}
            onDiscard={discardPending}
            disabled={current.state !== 'ready'}
          />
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

function PendingBanner(props: {
  operation: PendingOperation
  status: PendingStatus
  onRetry: () => void
  onCheck: () => void
  onDiscard: () => void
  disabled: boolean
}) {
  const label = actionLabel[props.operation.action]
  if (props.status === 'checking') {
    return <Spinner label={`Checking whether your earlier ${label} was recorded…`} />
  }

  return (
    <div className="pending-banner" role="status">
      <p>
        <strong>Your earlier {label} could not be confirmed.</strong>{' '}
        {props.status === 'unconfirmed'
          ? 'The server shows no record of it yet. It may not have arrived, or it may still be in progress.'
          : 'The server could not be reached to check it.'}{' '}
        Retrying sends the same request again; it can never be recorded twice.
      </p>
      <div className="pending-actions">
        <button type="button" className="small" disabled={props.disabled} onClick={props.onRetry}>
          Retry {label} (same request)
        </button>
        <button type="button" className="secondary small" onClick={props.onCheck}>
          Check again
        </button>
        <button type="button" className="link" onClick={props.onDiscard}>
          Discard
        </button>
      </div>
    </div>
  )
}

function describeCommitted(committed: AttendanceRequest): string {
  const instant = committed.operation === 'ClockIn' ? committed.shift.clockInZurich : committed.shift.clockOutZurich
  const verb = committed.operation === 'ClockIn' ? 'Clocked in' : 'Clocked out'
  return instant
    ? `${verb} at ${formatZurich(instant)}. The time was recorded from the external Zurich time service.`
    : `${verb}. The time was recorded from the external Zurich time service.`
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
    case 'attendance.idempotency_key_reused':
      return 'This request no longer matches your current attendance. The status has been refreshed; start a new action if needed.'
    case 'employee.inactive':
      return 'Your account is inactive and cannot record attendance.'
  }
  return error.message
}
