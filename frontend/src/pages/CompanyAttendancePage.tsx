import { useState } from 'react'
import { getCompanyShifts, getEmployees, type Employee } from '../api'
import { Alert, DateRangeFilter, Pagination, ShiftTable, Spinner, type DateRange } from '../components'
import { useLoad } from '../hooks'
import { fullName } from '../format'

const PAGE_SIZE = 15

/** Company-wide attendance history for administrators, filterable by employee and Zurich date range. */
export function CompanyAttendancePage() {
  const [range, setRange] = useState<DateRange>({ from: '', to: '' })
  const [employeeId, setEmployeeId] = useState('')
  const [page, setPage] = useState(1)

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
          <button type="button" className="secondary small" onClick={reload}>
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

/** All employees (including inactive ones, whose history is kept), for the filter drop-down. */
async function loadAllEmployees(): Promise<Employee[]> {
  const all: Employee[] = []
  for (let page = 1; ; page++) {
    const result = await getEmployees(page, 100, true)
    all.push(...result.items)
    if (all.length >= result.totalCount || result.items.length === 0) return all
  }
}
