import { useState } from 'react'
import { getAttendanceSummary, getCompanyShifts, getEmployees, type Employee } from '../api'
import { Alert, DateRangeFilter, Pagination, ShiftTable, Spinner, type DateRange } from '../components'
import { useLoad } from '../hooks'
import { formatHoursMinutes, fullName } from '../format'

const PAGE_SIZE = 15

/** Company-wide attendance history for administrators, filterable by employee and Zurich date range. */
export function CompanyAttendancePage() {
  const [range, setRange] = useState<DateRange>({ from: '', to: '' })
  const [employeeId, setEmployeeId] = useState('')
  const [page, setPage] = useState(1)
  const [refreshKey, setRefreshKey] = useState(0)

  const [employees] = useLoad(loadAllEmployees, [])
  const [shifts, reload] = useLoad(
    () => getCompanyShifts({ ...range, employeeId: employeeId || undefined, page, pageSize: PAGE_SIZE }),
    [range, employeeId, page],
  )

  return (
    <div className="stack">
      <section className="card">
        <div className="section-head">
          <h2>Company attendance</h2>
          <button
            type="button"
            className="secondary small"
            onClick={() => {
              reload()
              setRefreshKey((k) => k + 1)
            }}
          >
            Refresh
          </button>
        </div>

        <DateRangeFilter
          value={range}
          onChange={(next) => {
            setRange(next)
            setPage(1)
          }}
        >
          <label>
            Employee
            <select
              value={employeeId}
              disabled={employees.state !== 'ready'}
              onChange={(e) => {
                setEmployeeId(e.target.value)
                setPage(1)
              }}
            >
              <option value="">All employees</option>
              {employees.state === 'ready' &&
                employees.data.map((employee) => (
                  <option key={employee.id} value={employee.id}>
                    {fullName(employee)}
                    {employee.isActive ? '' : ' (inactive)'}
                  </option>
                ))}
            </select>
          </label>
        </DateRangeFilter>

        {employees.state === 'error' && <Alert kind="error">Could not load the employee filter: {employees.message}</Alert>}
        {range.from && range.to ? (
          <PeriodSummary key={refreshKey} from={range.from} to={range.to} employeeId={employeeId || undefined} />
        ) : (
          <p className="muted small-text">Select a from and to date to see the totals for that period.</p>
        )}
        {shifts.state === 'loading' && <Spinner label="Loading attendance…" />}
        {shifts.state === 'error' && <Alert kind="error">{shifts.message}</Alert>}
        {shifts.state === 'ready' && (
          <>
            <ShiftTable shifts={shifts.data.items} showEmployee emptyText="No shifts match the selected filters." />
            <Pagination page={shifts.data} onPage={setPage} />
          </>
        )}
      </section>
    </div>
  )
}

/**
 * Totals computed by the server over every shift that started in the period (Zurich clock-in date), independent of
 * the history page below. Worked time is the exact duration of closed shifts; open shifts are counted, not timed.
 */
function PeriodSummary({ from, to, employeeId }: { from: string; to: string; employeeId?: string }) {
  const [summary] = useLoad(() => getAttendanceSummary({ from, to, employeeId }), [from, to, employeeId])

  return (
    <section className="summary" aria-labelledby="summary-title">
      <h3 id="summary-title">
        Summary {formatDate(from)} – {formatDate(to)}
      </h3>
      {summary.state === 'loading' && <Spinner label="Loading summary…" />}
      {summary.state === 'error' && <Alert kind="error">{summary.message}</Alert>}
      {summary.state === 'ready' &&
        (summary.data.employees.length === 0 ? (
          <p className="empty">No shifts started in this period.</p>
        ) : (
          <div className="table-wrap">
            <table>
              <thead>
                <tr>
                  <th>Employee</th>
                  <th className="num">Closed shifts</th>
                  <th className="num">Open shifts</th>
                  <th className="num">Worked (h:mm)</th>
                </tr>
              </thead>
              <tbody>
                {summary.data.employees.map((row) => (
                  <tr key={row.employeeId} className={row.isActive ? undefined : 'inactive-row'}>
                    <td data-label="Employee">
                      {row.employeeName}
                      {row.isActive ? '' : ' (inactive)'}
                    </td>
                    <td data-label="Closed shifts" className="num">
                      {row.closedShifts}
                    </td>
                    <td data-label="Open shifts" className="num">
                      {row.openShifts}
                    </td>
                    <td data-label="Worked (h:mm)" className="num">
                      {formatHoursMinutes(row.workedSeconds)}
                    </td>
                  </tr>
                ))}
              </tbody>
              {summary.data.employees.length > 1 && (
                <tfoot>
                  <tr>
                    <td data-label="Total">Total ({summary.data.totals.employees} employees)</td>
                    <td data-label="Closed shifts" className="num">
                      {summary.data.totals.closedShifts}
                    </td>
                    <td data-label="Open shifts" className="num">
                      {summary.data.totals.openShifts}
                    </td>
                    <td data-label="Worked (h:mm)" className="num">
                      {formatHoursMinutes(summary.data.totals.workedSeconds)}
                    </td>
                  </tr>
                </tfoot>
              )}
            </table>
          </div>
        ))}
      <p className="muted small-text">Shifts are counted on their Zurich clock-in date. Open shifts are counted but not included in worked time.</p>
    </section>
  )
}

/** yyyy-MM-dd as dd.MM.yyyy, matching the Zurich display format used elsewhere. */
function formatDate(isoDate: string): string {
  const [y, m, d] = isoDate.split('-')
  return `${d}.${m}.${y}`
}

/** All employees (including inactive ones, whose history is kept), for the filter drop-down. */
async function loadAllEmployees(): Promise<Employee[]> {
  const all: Employee[] = []
  for (let page = 1; ; page++) {
    const result = await getEmployees(page, 100, true)
    all.push(...result.items)
    if (all.length >= result.totalCount || result.items.length === 0) return all
  }
}
